# Terrain rendering architecture

## Decision

**The renderer must display the canonical terrain surface at the source lattice resolution everywhere.**
The current source pitch is 0.20 m on X, Y and Z. The renderer must not replace distant terrain with a separately sampled 6 m surface.

The purpose of optimization is to make the canonical source field cheaper to evaluate, cache, mesh, stream and draw. It is not to change the represented landform as the camera moves.

## Authoritative data

There is exactly one authoritative world field:

`TerrainWorldData.GetDensity(x, y, z)`

- The logical lattice is 0.20 m on all three axes.
- `TerrainDensitySource`, `TerrainLandform`, `TerrainNoise` and `TerrainCaveField` compose the default deterministic density.
- Sparse 16³ storage blocks contain edited/imported channel overrides at the same global sample coordinates.
- Density, MaterialId and Flags describe one world field. No renderer-specific source or alternate heightmap is allowed.
- Raycasting, editing and surface extraction must query the same field and use the same coordinate origin and sample pitch.

The logical lattice is approximately 266 billion samples. It must **not** be allocated as one dense array. The base field remains procedural and immutable; edited samples remain sparse. Cache only the source pages and surface data needed by the active workload.

## Geometry contract

Every rendered terrain surface is extracted from the canonical 0.20 m lattice.

- The same Surface Nets implementation and sampling rules are used throughout the world.
- Caves, tunnels, overhangs, cliffs, holes and detached solid volumes are represented by the same 3D density field. Do not reduce the source to a heightmap.
- A tile is an execution, cache, streaming and visibility unit only. Its dimensions do not define a different terrain resolution.
- Tile boundaries must use consistent neighbour samples/halo data so adjacent tiles produce a continuous surface with no cracks or duplicated faces.
- The camera may cause a tile to be loaded, retained or culled. It must not cause that tile to be rebuilt from a different sampling pitch.
- Frustum/occlusion/empty-volume tests may avoid work, but must be conservative: never omit a tile that could contain visible source-resolution surface geometry.

## Optimization belongs in the source and its access path

Optimize the cost of producing the canonical result:

1. Evaluate each source sample at most once per tile build and reuse the sampled page for meshing, gradients, materials and flags.
2. Keep source pages immutable while workers read them. Apply edits through sparse block copy-on-write and invalidate only dependent tiles.
3. Cache deterministic base-field samples or reusable field terms by source-page coordinates and version. Cache entries must not become a second authority; misses always resolve through the same `TerrainDensitySource`.
4. Reduce procedural evaluation cost by rejecting irrelevant spatial branches early and reusing shared noise/warp terms within a sample or page.
5. Schedule only source-resolution tiles needed by the visible/nearby world. Keep unchanged CPU packets and GPU buffers resident; never upload unchanged geometry.
6. Build tiles asynchronously with bounded work queues and explicit generations. A stale build may be shown temporarily only when it still represents the same source pitch, then replaced by the latest source version.
7. Use conservative spatial metadata to discover potentially occupied tiles without generating a coarse replacement surface.

These optimizations may change when and where data is computed, not what geometry the source field describes.

## Current implementation mismatch (must be removed)

The current branch is transitional and does not satisfy this decision:

- `TerrainWorldSurfaceBuilder.OverviewStepMeters = 6` samples the same SDF on a 6 m pitch and creates a different, approximate global mesh.
- `TerrainChunkMesher` builds local tiles at the canonical 0.20 m pitch.
- `TerrainWorldScene` switches between the overview packet and a local 3 × 3 × up to 3 detail window.
- The renderer clips one mesh inside the other mesh's footprint.

Even though both builders query `TerrainWorldData`, their sampling lattices are different. Therefore they do **not** render the same surface. This is the source of shape differences and makes seams/holes possible when the two representations are switched or clipped.

The following are transitional mechanisms, not desired architecture:

- `TerrainWorldSurfaceBuilder` and its 6 m overview packet.
- `DetailActivationDistanceMeters`, `UseDetailedSurface` and overview/detail switching.
- Overview/detail replacement clipping in the terrain shader.
- Full-world overview rebuilds after moving or evicting the detail window.

Do not fix their inconsistencies by adding more special-case clipping rules. Replace the two-path model with one source-resolution tiled surface pipeline.

## Migration sequence

1. Make the 0.20 m tile mesher the only geometry extraction path.
2. Introduce a conservative source-space tile discovery/visibility index that can find exterior surfaces and internal 3D surfaces without building an approximate render mesh.
3. Stream and cache source-resolution tiles independently of camera distance. Draw every visible ready tile; keep the previous valid tile until its replacement is ready.
4. Remove the 6 m overview packet, overview dirty/build lifecycle, detail-window replacement and related shader clip flags.
5. Make edits invalidate only tiles intersecting the changed SDF bounds plus the mesher halo. Keep unchanged CPU/GPU tile caches untouched.
6. Verify neighbouring tile seams, caves/overhangs, camera movement, horizontal slicing and brush ray hits against the same source lattice.

Do not claim the migration complete until the renderer has no alternate low-resolution surface path and the full visible landscape is drawn from source-resolution tiles.

## Performance constraint

A 0.20 m full-world dense density array would be roughly 532 GB for 16-bit density alone. Full source fidelity therefore requires sparse/procedural source storage and demand-driven processing, not a dense global allocation. Streaming and visibility culling are allowed; geometric LOD that changes the sampling pitch is not.
