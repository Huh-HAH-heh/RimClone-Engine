> **Current decision (supersedes this document's earlier adaptive-mesh target):** follow [Uniform source-resolution terrain rendering](terrain-uniform-source-rendering.md). First render the canonical 0.20 m source lattice without the 6 m overview or camera-distance mesh substitution. Optimize storage, source evaluation, caching and streaming without changing the surface reconstruction. Adaptive geometry/variable cell widths are not the current objective.

# Integration plan: sparse adaptive 3D terrain

This document maps the relevant research/production techniques to the existing RimClone C# terrain pipeline. It is an implementation plan, not a statement that these systems already exist.

## Executive decision

Do not add OpenVDB, NanoVDB or an external voxel engine as a hard runtime dependency in the first iteration.

Implement the required data structures and algorithms in C# around the existing `TerrainWorldData`. Use OpenVDB as the sparse-storage design reference, AMR and screen-space error for refinement, topology-aware adaptive Dual Contouring for surface extraction, and GigaVoxels for demand-driven scheduling/streaming. Consider NanoVDB only later as an optional immutable GPU snapshot format, and Nanite-like clustering only after adaptive mesh generation is correct.

The intended result is one feature-aware adaptive 3D hierarchy and one connected surface. There must not be a separate far-world mesh and near-world mesh.

## Existing code and integration points

| Existing code | Current responsibility | Integration |
|---|---|---|
| `TerrainWorldData.GetDensity` | Authoritative procedural SDF plus edited sparse overrides | Keep as the only authority. Add world-space/node-bounds sampling APIs without creating a second field. |
| `TerrainDensitySource` | Composes the landform, noise, cliff and cave field | Add conservative bounds/feature queries for a spatial AABB. |
| `TerrainLandform` / `TerrainNoise` | Procedural macro relief and noise | Expose reusable field terms and conservative local variation/error bounds. |
| `TerrainCaveField` | Explicit capsule/ellipsoid air volumes | Expose conservative bounds for every primitive so hierarchy classification cannot miss an interior tunnel just because node corners have the same sign. |
| `TerrainStorageBlock` | Sparse edited/imported 16³ channel overrides | Keep as mutable-world override storage. Do not mix it with derived hierarchy caches. |
| `TerrainTileSnapshot` | Immutable read view for worker meshing | Evolve into an immutable source-page snapshot containing edit-page references and reusable base-field samples/summaries. |
| `TerrainChunkMesher` | Uniform 0.20 m Surface Nets extraction | Keep as the correctness baseline and fine leaf implementation while a separate adaptive mesher is developed. |
| `TerrainWorldSurfaceBuilder` | Separate 6 m global overview | Transitional only. Remove from the active path after the adaptive hierarchy covers the visible world. |
| `TerrainWorldScene` | Fixed 3×3×up to 3 local detail window, batches and overview switching | Replace its selection logic with hierarchy traversal and patch residency. Retain generation-based stale-build handling. |
| `VulkanTerrainRenderer.UploadTerrainChunk` | Persistent GPU buffers and geometry-hash upload suppression | Preserve this cache behaviour. Generalize chunk identity to adaptive patch/node identity. |

The project currently targets .NET 10 and references BRUTAL/Vulkan packages; it has no OpenVDB or native interop dependency. OpenVDB itself is a C++ library whose current build requires a matching C++17 compiler and CMake. A native bridge would add packaging, ABI and deployment costs to a project that currently ships as a C# executable. Keep that option out of the critical path.

## 1. VDB-inspired source hierarchy (C#)

Create a new `TerrainSourceHierarchy` subsystem. It is a derived spatial index/cache over `TerrainWorldData`, not another owner of terrain data.

Suggested files:

- `TerrainNodeKey.cs`: stable Morton or level/X/Y/Z address.
- `TerrainNodeSummary.cs`: compact conservative summary for one source-space volume.
- `TerrainSourceHierarchy.cs`: sparse child lookup, split/merge, revision propagation and summary cache.
- `TerrainSourcePage.cs`: immutable cached page of base samples plus sparse override references.
- `TerrainFieldBounds.cs`: interval/feature-bound operations for the current density composition.

A node summary should contain at least:

- source-space AABB and hierarchy level;
- conservative density interval `[MinDensity, MaxDensity]`;
- a conservative surface/interpolation error bound;
- feature/topology flags (possible zero crossing, known cave/primitive intersection, edited override present, uncertain);
- source revision and child residency state.

A node can be safely classified as entirely solid or entirely air only when the density interval is strictly on one side of zero. Otherwise it remains a surface/uncertain candidate and may need subdivision.

**Do not classify using only the eight corners.** A tunnel, thin wall or detached solid can lie entirely inside a node. In this codebase the cave field is built from explicit capsules and ellipsoids, so expose their conservative AABBs and test node intersection. For the noisy landform, start with a proven conservative interval or Lipschitz bound; if a safe bound is not available, mark the node uncertain and subdivide. Never turn an unproven heuristic into an empty-space rejection.

OpenVDB's relevant idea is that large uniform regions can be represented by tile values while unique detail is stored in leaves, with active/topology-aware traversal and pruning. Reuse this principle, but do not attempt to clone the entire OpenVDB API.

### Source page cache

Today the edit dictionary contains only explicit modified/imported blocks; unedited density is recomputed procedurally through `TerrainDensitySource`. Add a separate derived cache for recently requested base-field pages.

- Align page coordinates with the existing 16³ source sample block initially.
- Cache base density and, where useful, gradients/material/feature summaries.
- Keep cached base data immutable; edits remain copy-on-write overrides.
- Include the relevant source/edit revision in derived cache keys.
- Evict cold cache pages independently from edited data.
- A cache miss always resolves through `TerrainWorldData` / `TerrainDensitySource`.

This should reduce repeated Perlin/landform/cave evaluation across raycasts, hierarchy classification and meshing.

## 2. AMR + feature-aware classification

Do not choose node size from camera distance alone. Use two independent constraints:

1. **Visual error:** estimate how the node's maximum geometric approximation error projects to pixels using the actual camera projection.
2. **Feature/topology safety:** detect local density variation, zero-set possibilities, thin features, high gradients/curvature, explicit cave primitives and edited data.

Refine when either constraint requires it.

An initial screen-space target can be around 0.5–1 pixel of geometric deviation, but treat this as a tunable quality budget, not a magic distance threshold. Use hysteresis for split/merge decisions to avoid oscillating node topology when the camera moves slightly.

Potential classification flow:

1. Test the node against the camera frustum plus a small prefetch margin.
2. Query conservative source bounds and known feature AABBs.
3. If the density interval excludes zero and no feature/edited data can cross the node, mark it solid/air and do not extract surface triangles there.
4. If the node may contain a surface, compute a conservative interpolation/curvature error.
5. Project that error into pixels at the node's nearest view depth.
6. Refine if projected error is over budget, if topology is uncertain, or if the minimum supported feature width is not safely resolved.
7. Stop at the finest supported source pitch (currently 0.20 m).

For a first prototype, use a small fixed set of aligned powers-of-two strides over the 0.20 m lattice (for example 1, 2, 4, 8, 16 base intervals) while retaining a single hierarchy and explicit transition ownership. This is a stepping stone, not the final output quality rule.

A Lipschitz interval around a node centre is one possible conservative bound:

`densityRange = [density(center) - L * radius, density(center) + L * radius]`

where `L` must be a proven upper bound for the complete composed field over the node. A finite-difference estimate is useful for ranking/refinement, but is **not** a safe empty-space proof. The current `TerrainLandform` includes warped Perlin noise, masks and piecewise terms; derive safe component bounds or fall back to subdivision when the bound is unknown.

## 3. Adaptive surface extraction

Prototype a separate `TerrainDualContouringMesher`; do not replace the current Surface Nets implementation in one jump.

- Sample the same authoritative density field and use edge intersections plus normals (Hermite data).
- Use a topology-aware/manifold variant of adaptive Dual Contouring.
- Balance neighboring hierarchy leaves (start with a 2:1 size rule) and define deterministic edge/face ownership.
- Generate transition faces from shared source samples; no arbitrary skirts and no overlap of independent meshes.
- Preserve material selection from the same solid-side source sample.
- Keep the existing uniform 0.20 m Surface Nets packets as the reference output on bounded volumes.

Dual Contouring is attractive because its feature-preserving variants support adaptive octree grids, crack-free extraction and sharp-feature retention. However, implementation details matter: ordinary adaptive contouring can still have manifold/intersection problems. Use a topology-preserving/manifold variant and prove it with tests before making it the production mesher.

Do not use Transvoxel and adaptive Dual Contouring simultaneously by default. Transvoxel is an alternative transition-cell technique for stitching selected resolution levels. Choose one transition strategy after a bounded prototype demonstrates which one fits the required full 3D topology.

## 4. GigaVoxels-style demand-driven scheduler

The GigaVoxels idea to integrate first is not its complete ray-casting renderer; it is that rendering demand drives data production and streaming.

Create a `TerrainBuildScheduler` with:

- a single owner of a priority queue;
- bounded async worker channels;
- immutable source-page snapshots;
- per-node generation/revision IDs;
- duplicate-request suppression;
- cancellation/obsolescence of work that is no longer visible or useful.

Suggested priority inputs:

- projected geometric error;
- current frustum visibility;
- distance to the camera and predicted camera movement;
- feature/topology uncertainty;
- whether the node is needed for an active brush/raycast;
- whether it is a child replacing a currently displayed parent fallback.

Workers build immutable patch packets and publish completion records. The render thread swaps a completed child patch into visibility only when its revision is valid. Keep the previous valid parent representation until then, within the same hierarchy region; never reveal a hole and never render overlapping parent and child surfaces at once.

Use Channels/bounded queues and callbacks or completion polling driven by the main loop. Do not use sleep-based workers or frame-thread blocking waits.

GPU feedback/ray-guided page requests can be investigated later. Initially, CPU frustum and screen-error traversal are simpler to debug.

## 5. NanoVDB and Nanite: later, optional stages

### NanoVDB

NanoVDB is a compact GPU-friendly representation of VDB and supports Vulkan/GLSL/HLSL workflows. Its key limitation for this use case is static tree topology: values can be changed, but changing topology requires rebuilding the affected representation. That makes it a possible GPU snapshot/cache for relatively stable hierarchy pages, not the mutable authoritative world.

First complete and benchmark the C# hierarchy. Only then measure whether packing visible hierarchy nodes/pages into a NanoVDB-compatible GPU snapshot is worthwhile.

### Nanite-like geometry clusters

After the adaptive mesher produces correct, coherent surface patches, optionally split large patch packets into render clusters and add per-cluster frustum/occlusion/screen-error culling. Keep this downstream of the SDF and adaptive mesher. It should not decide which source features exist and must not be used to hide topology defects.

## 6. Implementation stages and gates

### Stage A — baseline and bounded CPU harness

Create a local CPU-only benchmark/test harness around existing `TerrainWorldData` and `TerrainChunkMesher`.

Capture bounded reference volumes containing:

- smooth plateau and broad slope;
- sharp mesa edge and fractured ridge;
- the lower through-tunnel and a side chamber;
- a narrow shaft/skylight;
- a detached/overhanging feature;
- modified samples crossing a tile/page boundary.

Record reference density samples, surface packets, vertex/triangle counts, build time and allocations.

**Gate:** a repeatable reference dataset exists before introducing hierarchy heuristics.

### Stage B — source bounds + hierarchy classifier

Implement `TerrainFieldBounds`, cave primitive AABBs, node summaries and a sparse hierarchy. Compare every node classified as empty/solid against the finest reference in the bounded test volumes. Log how many nodes were proven empty/solid, remained uncertain and were subdivided.

**Gate:** no lost tunnel, detached component or surface crossing in the validation volumes. If a bound cannot prove emptiness, it must return uncertain.

### Stage C — adaptive selector

Add screen-space error and feature constraints. Produce a debug view that colors hierarchy leaves by level, error pixels, reason for refinement and confidence. No rendering replacement yet.

**Gate:** camera movement changes selected detail without changing the source field or losing features; split/merge hysteresis is stable.

### Stage D — adaptive Dual Contouring

Implement and compare to the 0.20 m Surface Nets reference. Test watertightness, manifold edges/vertices, transition faces, material boundaries and topological connectivity.

**Gate:** no T-junctions, cracks, self-intersections or missing cave connections in the bounded scenarios. Compare geometric deviation against the configured projected-error budget.

### Stage E — streaming and GPU integration

Connect the hierarchy selector to the bounded build scheduler and the existing hash-based Vulkan GPU cache. Keep a valid parent patch visible until all child patches needed to replace it are ready. Re-upload only changed patches.

**Gate:** no visible holes while moving, no repeated upload of unchanged geometry, bounded worker queue, no render-thread mesh builds or waits.

### Stage F — remove transitional dual-resolution code

Only after the adaptive hierarchy can cover the full visible landscape:

- remove the 6 m `TerrainWorldSurfaceBuilder` from the active rendering path;
- remove fixed 3×3×up-to-3 detail-window selection;
- remove overview/detail clip flags;
- remove `UseDetailedSurface` and distance-only detail activation;
- retain the existing SDF editor, raycaster and marker system by redirecting their invalidation/hit queries to the hierarchy.

Do not delete the old path before the new path passes the acceptance tests.

## 7. Measurements

Every stage should report:

- base density evaluations and page-cache hits/misses;
- hierarchy node count by level and node classification;
- number of feature-uncertain nodes;
- visible nodes and selected projected error;
- leaf cell widths and transition count;
- triangle/vertex count and surface deviation against the finest reference;
- build time, queue depth, stale jobs and allocations;
- resident CPU/GPU bytes and GPU uploads/skips;
- cave connectivity and mesh topology validation results.

The goal is not merely fewer triangles. The goal is fewer source evaluations and less memory for the same visible and topological fidelity.

## External technical references

- OpenVDB overview and sparse tile/voxel/background model: https://www.openvdb.org/documentation/doxygen/overview.html
- OpenVDB FAQ, tree model and thread-safety notes: https://www.openvdb.org/documentation/doxygen/faq.html
- OpenVDB build requirements (C++17 and CMake): https://www.openvdb.org/documentation/doxygen/build.html
- NanoVDB FAQ, GPU API support and static-topology limitation: https://www.openvdb.org/documentation/doxygen/NanoVDB_FAQ.html
- GigaVoxels, ray-guided streaming: https://www.icare3d.org/research-cat/publications/gigavoxels-ray-guided-streaming-for-efficient-and-detailed-voxel-rendering.html
- Dual Contouring of Hermite Data: https://doi.org/10.1145/566654.566586
- Manifold Dual Contouring: https://doi.org/10.1109/TVCG.2007.1012
- View-dependent refinement and screen-space error: https://www.microsoft.com/en-us/research/publication/view-dependent-refinement-of-progressive-meshes/
