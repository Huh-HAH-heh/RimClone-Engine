# Adaptive source grid and terrain pipeline redesign

**Status: Phase A started on `feature/adaptive-source-grid`. Continuous source evaluation, surface-space subdivision error and Hermite/QEF vertex placement and adaptive full-world detail-tile builds with a bounded shared-node cache are implemented; the active camera-driven LOD worker now builds adaptive source leaves with a per-node Transvoxel fallback when the hierarchy budget is exhausted or edge topology is incomplete; full mixed-resolution topology validation remains incomplete.**

Inspected branch: `feature/incremental-terrain-lod-selection`  
Inspected HEAD: `3fd864a45c9d751e8370590b79f3cf6fccaa32e6`

## 1. Problem statement

The terrain currently has three different concepts coupled together:

1. **Source sampling** — where the authoritative density field is evaluated and which sample spacing is available.
2. **Surface reconstruction** — how the density field becomes vertices and triangles.
3. **Residency and rendering** — which derived meshes are kept in CPU/GPU memory and submitted to Vulkan.

Changing the LOD of a regular mesh chunk does not solve the first two problems. It only changes the sample pitch of an entire chunk. The target is a genuinely adaptive 3D representation: a flat plateau should use large cells, a ridge should refine locally, and a cave or edited feature should refine only where required. A render region must not force every cell inside it to have the same resolution.

The source field remains authoritative. Meshes are disposable derived data. No geometry may be silently dropped, and unchanged geometry must not be uploaded again.

## Phase A implementation on `feature/adaptive-source-grid`

The first code slice now adds:
- continuous procedural density and material evaluators in world-space coordinates; the existing integer API remains a wrapper at canonical sample positions;
- quarter-position probes in the adaptive hierarchy for unedited source nodes, avoiding a dense finest-resolution volume;
- the same continuous probes in the active camera selector;\n- Hermite edge intersection samples with trilinear SDF normals;\n- a regularized 3×3 QEF solve for adaptive dual vertices instead of averaging edge crossings;
- a trilinear gradient estimate that converts density interpolation residual into an approximate zero-surface displacement in metres before projection;
- the early camera-LOD uniform-node classifier retains the raw density residual for its sign-uniform collapse proof, so it does not compare density units with geometric metres;
- a separate integer-sample path for nodes intersecting edited storage pages, which remain protected from coarse collapse;
- regression checks for exact lattice equivalence, sub-metre vertical variation and the plane gradient/error conversion.

The error estimate remains sampled rather than mathematically conservative. Authored cave/cliff bounds and edit-page occupancy still provide hard refinement gates. The QEF extractor is now used by the full-world detail-tile build path. The primary camera-driven LOD worker still constructs one regular Transvoxel grid per selected node; local variable cell sizes are not yet integrated into that path. Mixed-size edge connectivity remains unproven manifold and still needs boundary-edge and connected-component validation. The existing mixed-size edge connectivity remains unproven manifold and still needs boundary-edge and connected-component validation. No build or test result is claimed until the local .NET harness is run.

## 2. What the current code is actually doing

### 2.1 Active camera-driven path is still uniform inside each selected node

The active worker path is:

`TerrainLodBuildCoordinator → TerrainLodMeshWorkerPool → TerrainLodTransvoxelMesher`

- `TerrainLodSelector` selects octree nodes with a single LOD value.
- The current selector accepts LOD levels 0..3, corresponding to sample steps 1, 2, 4 and 8 metres.
- Each selected node is meshed as a regular `chunkCells³` grid. `TerrainLodChunkSamples.Capture` samples one uniform `LodStep` throughout that node.
- `TerrainLodTransvoxelMesher` runs the regular Transvoxel mesher and adds transition faces at node boundaries. It does not consume the variable-size leaves emitted by `TerrainSourceHierarchy.Build`.

Therefore, a 1 m LOD node is still a regular 32³ sampling block. There is no local 1 m refinement on a ridge while the neighbouring plateau inside the same block remains coarse.

Relevant files:
- `RimClone.Engine/Terrain/Transvoxel/TerrainLodSelector.cs`
- `RimClone.Engine/Terrain/Transvoxel/TerrainLodChunkSamples.cs`
- `RimClone.Engine/Terrain/Transvoxel/TerrainLodTransvoxelMesher.cs`
- `RimClone.Engine/Terrain/Transvoxel/TerrainLodMeshWorkerPool.cs`

### 2.2 The projection error is a density residual, not a measured surface error

`TerrainLodSelector.GetFieldInterpolationError` compares the actual density at 27 interior probes with trilinear interpolation from eight corners. It stores the largest absolute density difference. `EstimateProjectedError` then converts that value directly into pixels using projection scale and camera depth.

That is a useful heuristic, but it is not a direct measurement of the displacement of the zero surface. The source is a composite procedural field with warped Perlin terms, CSG-style min/max operations, caves and a cliff. A large density residual is not always the same as a large visible surface displacement. The current test also does not constitute a conservative proof that a node contains no hidden thin feature.

The latest run showed this symptom clearly:
- the final selection still contained 80,624 1 m leaves out of 80,914;
- the last full camera selection reported 11,551 projection splits and zero feature splits;
- 4 m leaves were absent in the final sample and 8 m leaves were absent at the end.

The queue fix did work: the final sample reached `pending_capture=0`, `queue=0`, `inflight=0`. The next problem is selection and representation, not another queue-capacity adjustment.

Relevant code:
- `TerrainLodSelector.ShouldSplit`
- `TerrainLodSelector.EstimateProjectedError`
- `TerrainLodSelector.GetFieldInterpolationError`

### 2.3 A variable-size source hierarchy exists, but it is not the active mesh path

`TerrainSourceHierarchy.Build` already emits different-sized octree leaves and stores surface corner data separately from uniform solid/air leaves. It is the closest existing prototype to the desired source representation.

However:
- hierarchy traversal is bounded to a requested tile and the built leaf arrays are discarded after extraction;
- the shared evaluation cache primarily shares large ancestor evaluations, not a persistent world-wide adaptive field;
- `TerrainAdaptiveChunkMesher` is an experimental adaptive dual-vertex extractor, not the current Transvoxel worker;
- that extractor averages edge crossings rather than solving a Hermite/QEF system, and the project documentation explicitly says mixed-size manifold/watertight validation is incomplete.

This is why the project currently has two partially overlapping approaches instead of one source-to-surface pipeline.

Relevant files:
- `RimClone.Engine/Terrain/TerrainSourceHierarchy.cs`
- `RimClone.Engine/Terrain/TerrainAdaptiveChunkMesher.cs`
- `docs/terrain-adaptive-representation.md`
- `docs/terrain-adaptive-hierarchy.md`

### 2.4 Visibility culling is not residency management

The Vulkan renderer draws the active full-world coverage and uses the camera frustum only to reject draw submission. The renderer code explicitly states that frustum culling does not evict CPU or GPU residency.

The latest run reached approximately:
- 27,108 CPU/GPU chunks;
- 32.37 million vertices and 57.53 million triangles;
- 5.73 GiB process working set and 3.38 GiB managed heap;
- up to 25,845 visible chunks and roughly 39 ms of terrain command recording;
- 49 logged frame-fence stalls.

At upload time, each chunk receives its own vertex and index buffers. The stored `GpuChunk` also retains its base and visual CPU packets and CPU index arrays. This creates significant per-chunk resource and managed-memory pressure. It is a separate problem from source sampling and must be solved separately.

Relevant files:
- `RimClone.Engine/Graphics/VulkanTerrainRenderer.Frame.cs`
- `RimClone.Engine/Graphics/VulkanTerrainRenderer.Terrain.cs`
- `RimClone.Engine/Terrain/TerrainWorldScene.cs`

## 3. Desired representation: one adaptive density hierarchy

The proposed direction is a **persistent, globally aligned adaptive SDF/octree**, not another region/chunk LOD system.

### 3.1 Keep the procedural field continuous

`TerrainLandform.EvaluateBaseSolidDistance` already accepts floating-point coordinates. The current `TerrainDensitySource.GetDensity(int x, int y, int z)` wraps that function in the fixed `TerrainGrid.SampleSpacingMeters` lattice.

Split these responsibilities:

- `EvaluateDensityMeters(Vector3 worldPosition)` — canonical continuous procedural density, caves and authored geometry;
- sparse edit overrides — authoritative high-resolution modifications, with edited pages forcing refinement in their bounds;
- integer/lattice accessors — convenience wrappers for existing tools and tests, not the definition of the field itself.

The adaptive hierarchy then decides which positions need samples. A coarse node can evaluate the continuous source at its own corners and error probes without first allocating every finest-grid sample in its volume.

The initial finest pitch should remain the currently supported 1 m until tests demonstrate that a thinner feature or edit requires a smaller pitch. Coarser levels should be dyadic (2, 4, 8, 16, 32 m, etc.) and selected independently per node. This is a starting ladder, not a fixed region layout or a final camera policy.

### 3.2 Each node stores approximation data, not a regular mesh

A node should contain compact metadata:

- globally aligned origin and level;
- child mask / child index when subdivided;
- conservative density interval and sign classification;
- a surface-distance/error bound;
- material and feature masks;
- source/edit revision;
- either a uniform solid/air value or a compact field interpolant.

Only leaves that may contribute to the zero surface need surface payload. A first implementation can use shared corner samples and trilinear interpolation. A later version can store corner derivatives / tricubic coefficients where smoother cross-level interpolation is worth the extra bytes.

The tree must persist across tile queries. Render tiles may be scheduling and upload pages, but they must not define the source hierarchy or force all their internal cells to one pitch.

### 3.3 Refinement must be based on the geometry of the zero surface

The selector should separate two decisions:

1. **Can this node contain a surface or protected feature?** Use conservative interval bounds, source feature bounds, edit occupancy and topology tests. If the entire node is provably positive or negative, keep it as a uniform tile.
2. **How accurately must the surface in this node be represented?** Measure an estimate or conservative bound on surface displacement, not just the raw density residual.

For an approximately signed-distance field, a useful local estimate is:

[
e_{surface} approx rac{|F(p)-\tilde F(p)|}{\max(|\nabla F(p)|,\epsilon)}
]

where samples are evaluated near the zero set. If the gradient bound or topology is uncertain, refine rather than trusting this estimate. Convert this world-space displacement to pixels only after estimating surface error:

[
e_{pixels}=e_{surface}\frac{H}{2\tan(\mathrm{FOV}/2)}\frac{1}{depth}
]

This avoids treating every change in scalar density throughout a volume as equally important to the visible surface.

A finite probe lattice is an estimator, not a proof. Tunnels fully enclosed inside a parent node, thin walls, detached solids, and high-frequency authored features need conservative feature envelopes or interval bounds that force refinement. Material/flag boundaries are independent refinement constraints.

### 3.4 Mesh the adaptive cells, not a resampled regular cube

The candidate extractor is **adaptive Manifold Dual Contouring** over a 2:1-balanced octree:
- record Hermite edge intersections and normals on sign-changing edges;
- solve a small QEF for the leaf's representative vertex instead of averaging crossings;
- connect vertices around adaptive primal edges with topology-aware traversal;
- preserve material/flags from the solid side;
- retain a global edge/vertex ownership rule so adjacent build pages produce identical seams.

This is a deliberate replacement for the current average-crossing prototype, not an instruction to promote that prototype unchanged. Manifold Dual Contouring is specifically designed for adaptive octree grids and manifold output; the implementation still requires local tests for our SDF composition and edits.

Render pages may group many adaptive cells into one packet. A page is an upload/work unit, not a uniform-resolution cell grid.

## 4. LOD and residency become separate

The tree describes the best available approximation of the source. The camera chooses which parts need a fine representation and which approximations should be resident.

Required behaviour:
1. Build a coarse world cover first.
2. Refine nearby or visibly important surface leaves in the background.
3. Keep the previous cover while a replacement subtree is incomplete.
4. Publish a complete replacement atomically, preserving a single visible representation per page.
5. Keep fine mesh data only in a bounded near/visible working set; far regions fall back to coarser coverage.
6. Retire old GPU allocations only after their frame fence is safe.
7. Do not rebuild or upload unchanged geometry.

The current code already has root coverage publication and safe buffer retirement. Keep those guarantees, but make the source hierarchy and mesh pages drive the coverage rather than one uniform pitch per node.

## Active camera-driven LOD bridge

The active `TerrainLodMeshWorkerPool` now uses `TerrainLodAdaptiveMesher`:
- camera selection still defines bounded page/root coverage and atomic publication;
- each selected node builds a globally aligned adaptive source hierarchy with a one-metre minimum interval; interior surface-error tolerance scales with the camera-selected node LOD (0.35 m × 2^LOD), while boundary-touching surface leaves refine to the shared minimum;
- each node query includes an overlap halo; surface leaves touching a node boundary are refined to the shared minimum so adjacent packets sample the same boundary;
- a bounded shared hierarchy cache is reused across workers and the full-world detail builder;
- a node falls back to the original Transvoxel mesher when the hierarchy exceeds its node budget or a sign-changing edge has fewer than three incident dual vertices;
- the selected node and transition mask remain the packet identity; mixed-size geometry itself is connected by the adaptive extractor.

This is the first runtime integration of adaptive cells into the camera-driven worker path. It is not yet a claim of production-safe manifold topology. The 2:1 mixed-ring regression checks scaled adjacency lookup, but multi-page boundary-edge, connected-component, winding and edit-regression tests remain required.

## 5. What BRUTAL can and cannot contribute

BRUTAL is intentionally a low-level framework, not a terrain engine. It provides useful primitives, but no ready-made adaptive density tree, terrain selector or adaptive contouring algorithm.

| BRUTAL component | Useful role in this design | Not its role |
|---|---|---|
| `Brutal.Memory.Mem`, `Brutal.Collections.NativeList<T>` | Unmanaged compact node/sample/mesh arrays, reusable worker scratch memory | Choosing source resolution or generating topology |
| `Brutal.Vulkan.Abstractions.BinaryTreeBufferPartitioner` | Buddy suballocation of differently sized ranges from a shared vertex/index buffer; frees can coalesce | Source-field storage |
| `Brutal.Vulkan.Abstractions.StagingPool` | Reusable staging buffers, command buffers and fences for batched uploads | LOD selection |
| `Brutal.MeshOptimizer` | Vertex-cache/fetch ordering and meshlet construction/bounds after adaptive extraction | Adaptive SDF sampling |
| `Brutal.Concurrency.Jobs.JobScheduler` | Coarse independent jobs where its scheduling model fits | The primary hot-path queue |

Do not move every node build into BRUTAL's `JobScheduler` without a reason: its `JobRunner` queues use locks and `JobScheduler.Wait()` busy-blocks the caller. Keep asynchronous bounded work submission and process page-sized batches rather than scheduling one tiny task per leaf.

Do not use mesh simplification as the answer to the source-grid problem. `MeshOptimizer.Simplify*` changes an already-built mesh. It may be a later, bounded secondary optimization, but it does not reduce procedural field evaluations or create locally variable source resolution. Meshlets and vertex-cache/fetch ordering are more directly useful for the rendering bottleneck.

A shared GPU buffer arena backed by VMA, with `BinaryTreeBufferPartitioner` ranges per mesh page, is a candidate to replace thousands of individual VkBuffer pairs. Use `StagingPool` where device-local uploads are introduced. Keep CPU and GPU allocation ownership on their proper threads.

## 6. Migration plan

### Phase A — prove the adaptive field independently

Create a deterministic CPU harness for the persistent hierarchy and its error criteria. Do not change the Vulkan renderer yet.

Required cases:
- flat plane and plateau: very large leaves, very few surface cells;
- smooth curved hill: gradual size changes driven by measured surface error;
- sharp ridge/cliff: small cells only around the high-curvature feature;
- tunnel with same-sign parent corners: feature bound prevents collapse;
- detached solid and thin wall enclosed by a parent node;
- material/flag boundaries;
- edits crossing hierarchy and page boundaries;
- identical globally aligned samples from neighbouring page queries.

Record field evaluations, node/leaf count by level, approximation error, build time, and temporary/retained bytes.

### Phase B — prove adaptive extraction

Replace the averaging prototype with adaptive Hermite/QEF contouring and topology-aware edge connectivity.

Acceptance gates:
- zero unmatched boundary edges on closed test surfaces;
- no T-junctions, duplicate faces or inverted seam polygons;
- stable connected-component count for tunnels and detached solids;
- material and flag preservation;
- mixed-level 2:1 neighbours remain watertight after local edits.

### Phase C — make the hierarchy persistent and incremental

Reuse unchanged nodes and samples across camera movement and overlapping render pages. An edit invalidates only intersecting nodes plus the required neighbour/balance halo. Source-version changes must not cause a full world rebuild.

### Phase D — connect the active scene pipeline

Move worker requests from one fixed regular node mesh to adaptive page extraction. Keep coarse root coverage as fallback and publish only complete pages. Track source hierarchy work separately from surface extraction.

### Phase E — bound CPU/GPU residency and draw overhead

- Retain full CPU mesh packets only where fast edits require them; distant GPU-resident pages should not automatically retain all CPU vertex/index arrays.
- Use shared GPU buffer arenas and reusable staging resources.
- Batch page/meshlet draws and test GPU-visible meshlet culling.
- Keep fine residency bounded by camera demand; do not use frustum culling as a substitute for cache eviction.

## 7. Required performance report

Every benchmark should report these independently:

- field evaluations and cache hits/misses;
- adaptive nodes/leaves by cell pitch;
- surface leaves vs uniform solid/air leaves;
- surface interpolation error in metres and projected pixels;
- hierarchy build, page extraction, CPU packet conversion and upload timings;
- triangles, vertices and bytes per page;
- CPU packet residency vs GPU residency;
- draw/meshlet count, visible count and command-recording time;
- queue depth, in-flight jobs, stale-generation discards;
- working set, managed heap and GPU buffer bytes;
- unchanged-geometry cache hits and actual GPU upload count.

Do not compare average FPS from runs with different editing/camera workloads without stating those differences.

## 8. References

- BRUTAL framework scope and libraries: https://github.com/stvnksslr/brutal
- Pujol & Chica, *Adaptive approximation of signed distance fields through piecewise continuous interpolation*, Computers & Graphics 114 (2023), DOI: https://doi.org/10.1016/j.cag.2023.06.020
- Pujol & Chica, SdfLib reference implementation (C++; mesh-input SDF builder, useful as an algorithm reference rather than a direct dependency): https://github.com/UPC-ViRVIG/SdfLib
- Schaefer, Ju & Warren, *Manifold Dual Contouring*, IEEE TVCG 13(3), 2007, DOI: https://doi.org/10.1109/TVCG.2007.1012
- OpenVDB tree/tile/background concepts: https://www.openvdb.org/documentation/doxygen/overview.html

---

This document records the proposed direction only. No runtime source code, mesher, worker scheduler or renderer was changed as part of this investigation. No build or test result is claimed.
