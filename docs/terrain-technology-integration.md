> **Current decision:** follow [Adaptive terrain representation and meshing](terrain-adaptive-representation.md). The earlier integration plan below is research background; its uniform-only interim decision is superseded.

# Integration plan: sparse adaptive 3D terrain

This document maps the relevant research/production techniques to the existing RimClone C# terrain pipeline. It is an implementation plan, not a statement that these systems already exist.

## Executive decision

Do not add OpenVDB, NanoVDB or an external voxel engine as a hard runtime dependency in the first iteration.

Implement the required data structures and algorithms in C# around the existing `TerrainWorldData`. Use OpenVDB as the sparse-storage design reference, AMR and screen-space error for refinement, topology-aware adaptive Dual Contouring for surface extraction, and GigaVoxels for demand-driven scheduling/streaming. Consider NanoVDB only later as an optional immutable GPU snapshot format, and Nanite-like clustering only after adaptive mesh generation is correct.

The intended result is one feature-aware adaptive 3D hierarchy and one connected surface. There must not be a separate far-world mesh and near-world mesh.

## BRUTAL runtime integration

The project uses BRUTAL as its low-level engine foundation rather than adding a second general-purpose engine on top of it. Keep using the framework's Vulkan/VMA, numerics, interop, mesh and native-library bindings where they match the workload.

### Mesh optimization already enabled

`TerrainGpuMeshAdapter.Build` now runs the native `Ahwoo.Brutal.MeshOptimizer` pipeline on every changed terrain packet:

1. `OptimizeVertexCache` reorders triangles inside each material/flags draw range.
2. `OptimizeOverdraw` runs on those reordered indices, independently for each draw range, with a 1.05 threshold.
3. `OptimizeVertexFetch` remaps the interleaved position/normal stream and all indices together. Unreferenced vertices are removed; the 16-bit index path is preserved when the resulting vertex count allows it.

The material ranges remain separate draw calls, so the optimizer is never allowed to reorder triangles across material boundaries. The operation changes buffer order and packing only; it does not move the surface, change source density, alter topology or repair seams. Existing geometry-hash suppression and persistent VMA buffers remain the final upload gate.

The full CPU conversion stage now runs inside `TerrainLodMeshWorkerPool`, immediately after a LOD packet is built. The prepared vertex/index arrays travel with that immutable result to the render thread. The renderer consumes them directly; it does not run the normal meshoptimizer pipeline while publishing a camera-selected LOD packet. Vulkan/VMA allocation, mapped-memory copy/flush, command recording and replacement publication remain on the render thread.

The temporary single-flight preview worker snapshots active packets and the edit list. It currently previews topology-neutral material Paint only. Packet-local vertex displacement for geometry brushes is disabled: each packet has incomplete boundary adjacency and independently rebuilt normals can move a shared edge differently. Geometry edits remain represented by the brush cursor/affected-area overlay until the coherent SDF remesh is ready. Completed Paint results are accepted only if the same base packet and expected visual hash are still resident. After the previous frame fence signals, at most eight Paint preview replacements are uploaded per frame. Transient previews skip meshlet/overdraw preparation; committed geometry receives the full pipeline.

Do not run `meshopt_simplify` indiscriminately on editable terrain. It simplifies an already-built triangle mesh, is not source-field compression, and can lose per-triangle material/flag boundaries unless the input is partitioned or attributes are handled explicitly. It is a candidate for separately cached far-distance render variants only after those variants have a measured error budget and a stable seam contract.

### BRUTAL concurrency decision

The bounded `Channel<T>` worker pool remains the terrain build scheduler. BRUTAL's `JobScheduler`/`JobRunner` source was inspected: job queueing and state transitions use locks, and `Wait()` busy-spins until completion. That API is useful for finite batch jobs, but it is not a better fit for the continuously changing camera/terrain request stream than the existing asynchronous, bounded channels with immutable snapshots and stale-generation rejection. Do not replace the worker pool with it or call `Wait()` from the frame loop.

### Memory and mesh containers

Use `Brutal.Memory` and `Brutal.Collections` for long-lived unmanaged data only when ownership and disposal are explicit and profiling shows a benefit. The current terrain packet contract uses immutable managed arrays, while mesher scratch buffers already use `ArrayPool<T>`; replacing those arrays with native lists would introduce lifetime/copying complexity without automatically eliminating the packet allocations. Preserve the immutable packet boundary until a measured end-to-end change can remove copies rather than merely moving them.

### Existing terrain algorithms

The current camera LOD path uses the bounded Transvoxel mesher. `TerrainLodAdaptiveMesher` and `TerrainSourceHierarchy` already exist as an adaptive alternative, but the adaptive path is not yet the camera worker's production mesher. Keep that distinction explicit. The adaptive mesher may fall back to Transvoxel when the hierarchy budget is exceeded or an incident edge ring is incomplete; switching it on globally requires cross-LOD seam tests for mixed adaptive/fallback neighbors, not only same-resolution tile-boundary tests.

The next production gate is to benchmark the adaptive worker path against the current Transvoxel path on the existing cave, cliff, edit-boundary and 2:1 transition fixtures. Compare watertight edge incidence, missing components, max surface deviation, build time, allocations and fallback frequency. Only then change the default worker mesher.

## External systems: adoption boundary

- **Godot Voxel Tools (Zylann):** use its octree streaming, Transvoxel implementation and edit/remesh scheduling as source references. Its storage, task and data types are coupled to Godot; do not add the whole Godot module as an engine dependency. Port only isolated algorithms with their upstream license and tests.
- **meshoptimizer `clusterlod.h`:** evaluate as a native C++ add-on for hierarchical clusters after coherent adaptive surface packets exist. It consumes triangle meshes; it does not replace the SDF hierarchy or transition topology.
- **OpenVDB:** consider only if profiling identifies source-field storage or neighborhood operations as the bottleneck. It requires a native C++ bridge and changes the memory/ABI/deployment story.
- **NanoVDB:** keep as a possible read-only GPU snapshot format; its static topology is a poor fit for the mutable authoritative edit store.
- **KSA spherical billboards:** reserve for distant planetary presentation once the world is actually projected onto a sphere. It is not a replacement for close-range caves, tunnels or overhangs.


## Existing code and integration points

| Existing code | Current responsibility | Integration |
|---|---|---|
| `TerrainWorldData.GetDensity` | Authoritative procedural SDF plus edited sparse overrides | Keep as the only authority. Add world-space/node-bounds sampling APIs without creating a second field. |
| `TerrainDensitySource` | Composes the landform, noise, cliff and cave field | Add conservative bounds/feature queries for a spatial AABB. |
| `TerrainLandform` / `TerrainNoise` | Procedural macro relief and noise | Expose reusable field terms and conservative local variation/error bounds. |
| `TerrainCaveField` | Explicit capsule/ellipsoid air volumes | Expose conservative bounds for every primitive so hierarchy classification cannot miss an interior tunnel just because node corners have the same sign. |
| `TerrainStorageBlock` | Sparse edited/imported 16³ channel overrides | Keep as mutable-world override storage. Do not mix it with derived hierarchy caches. |
| `TerrainTileSnapshot` | Immutable read view for worker meshing and hierarchy queries | Keep immutable page references and cached base-field samples; retain source-version validation for every worker result. |
| `TerrainChunkMesher` | Uniform 1 m Surface Nets extraction over bounded 8 m render tiles | Keep as a correctness/reference path and fallback; it is not the camera LOD production path. |
| `TerrainWorldSurfaceBuilder` | Legacy overview builder | Not used by the current full-world camera LOD path; remove only after confirming no diagnostic or fallback caller remains. |
| `TerrainWorldScene` | Full-world camera-driven LOD selection, root coverage publication, edit invalidation and bounded worker coordination | Preserve its generation checks, immutable captures and parent-to-child coverage publication while replacing only the mesher behind the worker pool. |
| `VulkanTerrainRenderer.UploadTerrainChunk` | Persistent VMA vertex/index buffers, geometry-hash upload suppression and fence-deferred retirement | Preserve this behaviour; the meshoptimizer pass runs before upload and never invalidates an unchanged packet. |

The project targets .NET 10 and uses BRUTAL's C# Vulkan/VMA and interop packages plus the native meshoptimizer binding. It does not currently ship OpenVDB/NanoVDB or a project-owned C++ terrain bridge. OpenVDB itself is a C++ library whose build and native bridge would add packaging, ABI and deployment costs. Keep that option out of the critical path until profiling proves the current source representation is the bottleneck.

## 1. VDB-inspired source hierarchy (C#)

`TerrainSourceHierarchy` already exists as a derived dyadic spatial index/cache over `TerrainWorldData`, not another owner of terrain data. The remaining work is to tighten conservative classification, compression, cache residency and invalidation; do not create a second hierarchy alongside it.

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

`TerrainAdaptiveChunkMesher` is the existing adaptive surface-extraction prototype. Do not add a second independent `TerrainDualContouringMesher` without first proving that the current implementation cannot meet the topology and error requirements. Keep the uniform Surface Nets implementation as a reference.

- Sample the same authoritative density field and use edge intersections plus normals (Hermite data).
- Use a topology-aware/manifold variant of adaptive Dual Contouring.
- Balance neighboring hierarchy leaves (start with a 2:1 size rule) and define deterministic edge/face ownership.
- Generate transition faces from shared source samples; no arbitrary skirts and no overlap of independent meshes.
- Preserve material selection from the same solid-side source sample.
- Keep the existing uniform 0.20 m Surface Nets packets as the reference output on bounded volumes.

Dual Contouring is attractive because its feature-preserving variants support adaptive octree grids, crack-free extraction and sharp-feature retention. However, implementation details matter: ordinary adaptive contouring can still have manifold/intersection problems. Use a topology-preserving/manifold variant and prove it with tests before making it the production mesher.

Do not use Transvoxel and adaptive Dual Contouring simultaneously by default. Transvoxel is an alternative transition-cell technique for stitching selected resolution levels. Choose one transition strategy after a bounded prototype demonstrates which one fits the required full 3D topology.

## 4. GigaVoxels-style demand-driven scheduler

The GigaVoxels idea to integrate first is not its complete ray-casting renderer; it is that rendering demand drives data production and streaming. The current `TerrainLodBuildCoordinator` plus `TerrainLodSelectionWorker` and bounded `TerrainLodMeshWorkerPool` already provide the core scheduling path. Evolve those classes rather than adding a competing scheduler.

The scheduler should retain:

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


## BRUTAL meshlet preparation (2026-12-20)

The active Ahwoo.Brutal.MeshOptimizer package (2026.10.2) exposes BuildMeshletsFlex, OptimizeMeshlet and ComputeMeshletBounds.

The LOD worker's prepared-mesh path now runs meshlet generation after Vertex Cache -> optional Overdraw -> Vertex Fetch:

1. Each TerrainDrawRange is partitioned independently. A meshlet never crosses a MaterialId/Flags boundary.
2. BuildMeshletsFlex uses 64 maximum vertices, 32 minimum triangles and 124 maximum triangles. Cone weight and split factor are enabled to improve the usefulness of later bounds.
3. OptimizeMeshlet reorders each cluster's local vertex and triangle payload.
4. ComputeMeshletBounds generates a sphere and normal-cone bound. Compact bounds metadata is retained in TerrainGpuMeshData.Meshlets and then GpuChunk.Meshlets.

Only compact bounds metadata is retained by the resident GpuChunk; meshlet-local vertex/triangle scratch arrays are pooled and returned after the worker finishes. This avoids duplicating the full topology in CPU memory before a Vulkan consumer exists. Transient brush previews skip meshlet building and still use ordinary indexed fallback geometry.

**Current limitation:** this is the CPU preparation stage, not Nanite and not yet cluster rendering. VulkanTerrainRenderer still issues its existing indexed draw ranges. Meshlet payload GPU buffers, task/mesh shader pipelines, indirect cluster submission, and GPU frustum/backface/occlusion culling remain future work. Meshlets do not reduce triangle count; hierarchical cluster LOD must be implemented separately after culling is validated.
