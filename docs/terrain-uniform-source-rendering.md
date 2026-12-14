> **Historical migration phase, not the final architecture.** This phase removed the 6 m overview and established the 0.20 m source path as a correctness baseline. It is superseded by [Adaptive terrain representation and meshing](terrain-adaptive-representation.md), where 0.20 m is the finest supported source pitch rather than a mandatory mesh-cell size.

# Uniform source-resolution terrain rendering (historical)

## Historical contract (superseded)

The renderer must consume the canonical terrain field at its native 0.20 m sample pitch. Camera distance must not replace the terrain with a coarser mesh. The current correctness-first pass intentionally accepts higher build time and memory use in exchange for removing the 6 m sampling path.

The source remains authoritative:

- `TerrainWorldData.GetDensity(x, y, z)` resolves the base procedural SDF plus sparse edits.
- `MaterialId` and `Flags` remain metadata on the same source lattice.
- The source pitch is `TerrainGrid.SampleSpacingMeters = 0.20f`.
- Sparse edited values remain in 16³ storage pages.
- Mesh/GPU packets are disposable derived caches, never a second terrain source.

## Implemented in this phase

- `TerrainWorldScene` no longer builds or stores a full-world 6 m overview mesh.
- `BuildInitial` returns no coarse packet. The first terrain packets are produced by the normal tile scheduler.
- Camera distance no longer enables/disables the detail representation.
- Each requested horizontal source window loads every vertical tile layer. This prevents a camera-centred Y range from accidentally excluding caves, overhangs, shafts or detached edited solids.
- Vulkan draws only non-negative 0.20 m source tiles. The overview draw and overview clipping flag are removed from the active frame path.
- The local view is initialized at 48 m and centred near the central massif. Existing settings are migrated to this view.
- Existing CPU/GPU packet hashes remain in place so unchanged meshes are not uploaded again.

The current working window is 5 × 5 horizontal render tiles. A tile is 32 source cells, so the window covers 32 × 32 m in X/Z and the full 100 m vertical world. It requests 400 tile volumes; most volumes are empty and produce no GPU packet.

## Important scope limit

This phase deliberately removes the far-world 6 m overview. It does **not** yet stream the entire 4.6 km world at 0.20 m. It renders the local 19.2 m horizontal working window around the camera target. Moving the strategy camera moves this window. A global 20 cm view would require demand-driven page streaming and a very large amount of surface geometry; it must not be faked by silently switching back to a coarse mesh.

## Surface reconstruction limitation

The current `TerrainChunkMesher` is still Surface Nets. It reads the 0.20 m source samples, interpolates sign-changing edge crossings and averages them into one vertex per active cell. This removes the 6 m downsampling, but it is not a mathematically exact representation of the continuous zero set of the SDF.

Before claiming geometric equality, the project must define one reconstruction rule between lattice samples and make meshing, raycasting, collision and editing use that same rule. The candidate reference is a piecewise-linear tetrahedral reconstruction with Marching Tetrahedra, or another method proven against the chosen interpolation. Tests must compare the generated triangles and ray intersections with the reconstructed source field, including tunnel walls and thin features.

## Next optimization work (must preserve source semantics)

1. Add immutable/lazy 16³ source pages that cache the exact evaluated float density and reuse samples across neighbouring render tiles. Do not quantize this cache further.
2. Keep edited channels as sparse copy-on-write overrides; invalidate only affected source pages and adjacent surface tiles.
3. Add conservative page summaries (density interval, feature flags, material/flag masks) to skip page evaluation only when absence of a zero crossing is proven.
4. Add a bounded page cache with explicit residency/eviction. Eviction may discard cached values, never source data.
5. Add demand-driven scheduling based on visible pages and camera movement. Screen-space error may prioritize/reside pages, but must not choose a coarser surface.
6. Compare output against the canonical 0.20 m field and track source evaluations, cache hit rate, page bytes, build time, triangles and GPU upload bytes.

OpenVDB-style sparse tiles/pages and GigaVoxels-style demand-driven streaming are data-management ideas here. AMR is used only to index/cache regions at different grouping sizes, not to change the 0.20 m surface reconstruction. NanoVDB is a later optional GPU cache. Nanite-style clustering is not part of the correctness baseline.

## Validation

Run locally from the repository root:

~~~powershell
dotnet build .\\RimClone-Engine.sln -c Release
dotnet run --project .\\RimClone.Engine.Terrain.Tests\\RimClone.Engine.Terrain.Tests.csproj -c Release
~~~

The harness includes checks that the scene reports the canonical 0.20 m step, creates no initial overview packet and never enables an overview representation. It also retains the bounded source/hierarchy and detached-solid tests.

No build/test result is claimed until these commands have actually completed successfully.
