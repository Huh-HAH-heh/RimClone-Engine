# Adaptive terrain representation and meshing

**Status: architecture decision; implementation not yet complete.** This document supersedes the uniform-only target in `terrain-uniform-source-rendering.md` and the earlier adaptive prototype notes. It is the current implementation target for RimClone's terrain.

## Decision

Build one **error-bounded adaptive representation of the authoritative 3D field**, then extract its surface with **Manifold Dual Contouring (MDC)**.

The goal is not a fixed-resolution voxel terrain and not a near/far pair of meshes. It is one sparse, self-simplifying model:

- homogeneous volume is represented by a coarse node or rejected as proven solid/air;
- smooth surface can be represented by large cells and large polygons;
- curvature, sharp features, caves, thin walls, detached solids and edits force local refinement;
- refinement stops when the local approximation error and topology checks pass, or at the 0.20 m source limit;
- the renderer receives only the triangles extracted from this same adaptive representation.

A 10 m face on a quiet plateau and roughly 1 m faces around a ridge are both normal outcomes. Exact cell widths follow the dyadic hierarchy (with the current 0.20 m finest pitch: 0.2, 0.4, 0.8, 1.6, 3.2, 6.4, 12.8 m, etc.); the dimensions of a worker batch or render cache must not dictate geometric resolution.

## 1. One authority, one reconstruction

Keep `TerrainWorldData` as the only editable world authority:

- deterministic procedural density from `TerrainDensitySource`;
- sparse edited/imported density overrides;
- MaterialId and Flags at the same global sample coordinates;
- one global origin and 0.20 m finest supported pitch.

Do not allocate the theoretical 23,041 × 501 × 23,041 lattice densely. Base terrain stays procedural; edited data stays sparse.

Define one canonical reconstruction between the finest samples. Every consumer—adaptive field construction, raycast, brush hit testing, collision and mesh extraction—must query that same reconstruction. The adaptive representation is a cached approximation of this authority, never a second independent heightmap or density source.

### Source continuity prerequisite

Before building tricubic/C1 interpolants, fix and test discontinuities in the source function itself. The current `TerrainDensitySource.GetDensity` adds the 0.12 m detail-noise term only when `MathF.Abs(density) < 0.65f`. That hard gate can create a small density jump at the band boundary. Replace it with an explicit smooth fade across a documented band (and add regression samples immediately on both sides); this intentionally changes the field by at most the existing noise amplitude and must be validated against the current terrain. The `min/max` CSG composition can still create derivative kinks; preserve those as sharp features and refine locally rather than globally smoothing them.

### Adaptive field node

Use a globally aligned sparse octree (or equivalent dyadic hierarchy). A node stores compact, immutable derived data:

- integer source-space origin and level / cell width;
- conservative density interval and possible feature/topology flags;
- a local field interpolant (initially trilinear; tricubic Hermite when C1 continuity is needed and measured cost justifies it);
- approximation error, normal/gradient variation and source revision;
- references to child nodes, or a leaf payload.

The node is not a uniform voxel block. It represents a continuous local approximation over its bounds. Coarse nodes cover simple space; only difficult areas have descendants.

### Continuity across different node sizes

Adjacent interpolants must agree on shared boundaries. C0 continuity is mandatory to prevent cracks in the field; C1 continuity is preferred where smooth normals matter.

Do not independently fit neighboring nodes and assume they will join. Reuse shared corner/edge/face samples and enforce boundary constraints. If constraining a fine node to a coarse neighbor would exceed the error budget, refine the neighbor locally. Balance only where the boundary error requires it; do not globally expand the entire tree just to satisfy a blanket 2:1 rule.

## 2. When a node may remain coarse

The subdivision decision combines **field approximation error** and **feature/topology safety**. Camera distance is not the primary simplification rule.

For every candidate node:

1. Fit its interpolant from shared source samples and, for tricubic data, shared derivatives.
2. Evaluate the original source field at reusable interior probes (at minimum the 3×3×3 points formed by corners, edge midpoints, face centers and center).
3. Measure maximum probe error and RMS error in world-space density units; compare normals/gradients where the interpolant is used for geometry.
4. Inspect the interpolated zero-set topology and the number/connectivity of Hermite crossings.
5. Subdivide if the error limit is exceeded, a surface component may be hidden inside the node, topology is ambiguous, a sharp feature cannot be represented, or edited data requires finer detail.

RMS error alone is insufficient: a very thin tunnel or detached solid can occupy a tiny fraction of a node and barely affect its RMS. Use a maximum-error check plus conservative feature bounds and topology tests.

### Conservative empty-space rejection

Eight corner signs are not enough. A tunnel or isolated solid can be fully enclosed inside a node while every corner has the same sign.

A node may be marked ProvenSolid or ProvenAir only if a conservative bound for the complete composed field excludes zero throughout the node and no edited block or known feature can intersect it. For this terrain:

- expose individual capsule/ellipsoid bounds from `TerrainCaveField`, not just broad cave activation boxes;
- retain conservative bounds for the artificial cliff;
- derive local variation/error bounds for each landform/noise term, using its amplitude and frequency;
- if a valid bound is unavailable, classify the node as uncertain and refine it. Never turn a heuristic corner test into an empty-space proof.

Any edited storage block intersecting a node initially forces refinement to the edit resolution. After the edit is committed, the node may coalesce again only after it passes the same error and topology tests. This gives the data its self-simplifying behavior without losing edits.

## 3. Surface extraction: Manifold Dual Contouring

Use **Manifold Dual Contouring**, not uniform Surface Nets followed by arbitrary triangle decimation.

For each active leaf:

- find zero crossings on its edges against the same adaptive field;
- compute Hermite data: crossing positions and normals;
- accumulate a Quadratic Error Function (QEF);
- solve for a representative vertex, clamped/regularized to the cell as required;
- retain multiple disconnected contour components when they exist.

Then simplify bottom-up only when both conditions hold:

1. the merged QEF/geometric error is below the world-space tolerance;
2. the manifold/topology criterion says the merge is safe.

The topology test is essential. A low QEF residual by itself can collapse two nearby tunnel walls, merge disconnected sheets or create non-manifold edges. The manifold variant uses topology-aware vertex clustering; polygon connectivity is generated by recursive cell/face/edge traversal across the octree. This is the mechanism that allows different cell sizes to connect without ad-hoc per-chunk crack patches.

The output may contain quads internally, then be deterministically triangulated for Vulkan. Triangles at transitions are allowed; they are a consequence of the actual adaptive topology, not a global triangulation density.

## 4. What controls detail

Start with a **world-space error budget** so geometry does not change merely because the camera moved. Use feature safety as a hard lower bound on simplification:

- flat and smoothly curved areas can merge into large cells;
- ridges, cliff edges, high curvature and sharp intersections stay smaller;
- caves and tunnels refine along the full 3D boundary, including roof, floor and branches;
- thin walls and detached volumes trigger topology refinement even if the average error is small;
- edit regions refine locally, then may simplify again after validation;
- MaterialId/Flags are carried as surface attributes. A material boundary must not silently average IDs; split or assign the boundary according to an explicit material rule.

A screen-space error target may later be used to prioritize work or refine visible patches further. It must not be allowed to erase a topological feature or select a different source field. There is no separate far-world mesh.

## 5. Runtime, streaming and GPU cache

The hierarchy is global and keyed by stable, globally aligned node addresses. Render/worker batches are scheduling and residency units only; they do not define mesh resolution.

- Build only nodes required by the visible/requested world, then retain them in a bounded cache.
- Workers read immutable node/source snapshots. Edits publish a new revision; stale builds are discarded by generation.
- An edit invalidates only intersecting adaptive nodes, their boundary dependents and affected surface packets.
- CPU field nodes and mesh packets have separate bounded caches.
- GPU buffers are keyed by stable patch/node identity plus geometry revision/hash. Unchanged geometry is never uploaded again.
- A node cache miss resolves from the same `TerrainWorldData`; eviction discards only derived data.

Diagnostics must report node counts per level, active surface leaves, proven solid/air nodes, uncertain nodes, maximum/RMS approximation error, topology-forced refinements, source evaluations, cache hit/miss/eviction, mesh vertices/triangles, CPU/GPU bytes, build time and actual GPU upload bytes.

## 6. Migration from the current code

The current branch is a transition, not the final design:

- `TerrainWorldData` is a suitable authoritative source and sparse edit store.
- `TerrainSourceHierarchy` is only a bounded classification prototype. Its current global height interval is too broad to identify locally smooth surface regions; consequently, most nodes in the 1–99 m vertical band keep refining. It does not currently drive the mesher.
- `TerrainChunkMesher` is still uniform 0.20 m Surface Nets over fixed 32³-cell tiles.
- `TerrainWorldScene` still requests a fixed 5×5 horizontal window through the full vertical world.
- The 6 m overview path has been removed, but it has not yet been replaced by adaptive mesh extraction.

### Performance foundation now implemented on this branch

These changes reduce repeated source work and GPU payload without pretending that adaptive geometry is already complete:

- `TerrainBaseDensityPageCache` stores the exact procedural base-density values in a bounded 512-page cache (16³ samples/page; 8 MiB payload budget). Pages are shared by world queries and render snapshots. Edited `TerrainStorageBlock` values remain authoritative overrides and are never cached as base data.
- Page samples are filled lazily and published once with `Interlocked.CompareExchange`. There is no page-wide lock or precomputation of samples a tile never uses. Active tile snapshots release page references as soon as their mesh build completes.
- `TerrainTileSnapshot` keeps a direct page reference for each storage-page slot, avoiding a concurrent-dictionary lookup for every sample inside one tile.
- The mesher reuses its large density and cell-map scratch arrays through `ArrayPool<T>`; material lookup accepts the already-known solid endpoint and no longer recalculates SDF solely to confirm solidity.
- The GPU adapter now retains indexed geometry, sharing a source vertex between triangles with the same material/flags. Vulkan uses separate persistent vertex and UInt32 index buffers and indexed draws. BRUTAL `Ahwoo.Brutal.MeshOptimizer` reorders each material range for the GPU vertex cache. The existing geometry-hash skip still prevents re-uploading unchanged packets.
- Performance UI reports page-cache residency/hits/misses, computed/reused samples, and separate GPU vertex/index payload bytes.

This pass is not a substitute for the adaptive hierarchy or Manifold Dual Contouring. It improves the current uniform reference pipeline and provides reuse/telemetry that the future adaptive implementation can keep. The page cache's memory figure is payload only; managed object/array headers and the small active-snapshot working set are additional.

Do not wire the existing hierarchy to the current mesher and call that adaptive rendering. The mesher must consume adaptive leaves and produce correct mixed-resolution connectivity first.

### Implementation order

**A. Adaptive field prototype**

- Define the canonical sample interpolation and floating-point query contract.
- Add a per-node interpolant and reusable shared sample cache.
- Implement the error estimator and conservative feature bounds.
- Test planes, spheres, noisy surfaces, thin walls, caves and detached solids.
- Show that node count decreases on flat terrain while the maximum field error stays under tolerance.

**B. Manifold adaptive mesher**

- Implement Hermite crossings, QEF solve, topology-safe clustering and recursive adaptive connectivity.
- First validate small synthetic fields, then bounded crops of the actual terrain.
- Compare against a 0.20 m uniform reference mesh using Hausdorff distance, normal deviation, connected-component count, boundary-edge count and manifold checks.
- Do not replace the active renderer until there are zero unintended boundary edges/cracks and the topology tests pass.

**C. Incremental world integration**

- Replace fixed-resolution tile meshing with adaptive node/patch builds.
- Add neighbor-boundary invalidation and local edit rebuilds.
- Keep generation checks, immutable worker snapshots, geometry hashes and persistent GPU buffers.
- Expand visible-world streaming only after CPU, memory and GPU budgets are measured.

## 7. Acceptance tests

The adaptive implementation is not accepted until it passes all of these:

1. A plane and a broad smooth plateau collapse to a small number of large cells.
2. A curved hill refines only until its measured geometric/field error is within tolerance.
3. A thin wall and a detached solid fully enclosed inside a coarse node are not discarded.
4. Every authored cave tunnel and connecting shaft survives, even when the parent node's corners have the same sign.
5. Sharp cliffs retain their edge and do not get rounded away by QEF merging.
6. Mixed-size neighboring cells create a watertight, 2-manifold mesh without cracks, T-junctions or duplicate faces.
7. MaterialId and Flags survive extraction without accidental averaging across boundaries.
8. Editing one small area invalidates only dependent nodes/patches; unrelated geometry hashes and GPU buffers remain unchanged.
9. Adaptive output stays within the configured Hausdorff/normal error against the uniform 0.20 m reference on bounded test crops.
10. Instrumented flat terrain uses substantially fewer source evaluations, nodes and triangles than the uniform reference.

No performance or correctness claim is made until the local test harness has run and reported these metrics.

## References and why these methods were selected

- Ju, Losasso, Schaefer, Warren, **Dual Contouring of Hermite Data** (SIGGRAPH 2002): adaptive octree contouring, Hermite crossings, QEF simplification and recursive polygonization. https://doi.org/10.1145/566570.566586
- Schaefer, Ju, Warren, **Manifold Dual Contouring** (IEEE TVCG 2007): topology-aware vertex clustering that preserves closed 2-manifold output under adaptive simplification. https://doi.org/10.1109/TVCG.2007.1012
- Pujol, Chica, **Adaptive Approximation of Signed Distance Fields through Piecewise Continuous Interpolation** (Computers & Graphics 2023): octree SDF approximation, error-driven subdivision and C0/C1 continuity across differently sized nodes. https://doi.org/10.1016/j.cag.2023.06.020
- OpenVDB `volumeToMesh` is a useful practical reference for an adaptivity threshold that trades polygon count against isosurface deviation, but introducing its C++ runtime into this C# engine is not required. https://www.openvdb.org/documentation/doxygen/namespaceopenvdb_1_1v14__0_1_1tools.html
- Transvoxel is designed to stitch block meshes at differing voxel resolutions. It is a valid technique for a block-LOD architecture, but it is not the primary choice for this single adaptive-octree representation. https://transvoxel.org/
