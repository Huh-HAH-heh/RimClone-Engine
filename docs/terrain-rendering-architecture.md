> **Current decision:** follow [Adaptive terrain representation and meshing](terrain-adaptive-representation.md). This document is background architecture; where it conflicts with the current decision, the linked document is authoritative.

# Adaptive terrain data and rendering architecture

## Decision

**Use one authoritative 3D terrain field and one adaptive representation of that field.**
Every visible surface feature receives only as much spatial detail as it needs to preserve its shape at its current projected size. Flat, homogeneous areas are stored and processed compactly; ridges, cliffs, caves, tunnels, overhangs and small visible features are refined automatically.

This is neither a fixed 1.00 m grid across the entire world nor a separate 6 m far-world mesh. Resolution varies locally inside one hierarchy and one connected surface. The camera affects the required precision, but camera distance alone must never decide whether an actual terrain feature exists.

## 1. Authoritative source field

There is exactly one authoritative world field:

`TerrainWorldData.GetDensity(x, y, z)`

- Current finest supported lattice pitch is 1.00 m on X/Y/Z.
- `TerrainDensitySource`, `TerrainLandform`, `TerrainNoise` and `TerrainCaveField` compose the deterministic base density.
- Sparse 16³ storage blocks contain edited/imported channel overrides on the same global coordinates.
- Density, MaterialId and Flags describe the same world locations.
- Editing, raycasting, hierarchy construction and surface extraction must resolve through the same source API and origin.
- The source field is the authority. A hierarchy node, cached sample, density range or render packet is derived data and can always be rebuilt.

The current 1.00 m pitch is the finest source/edit resolution supported by this implementation, not a requirement to sample every cubic metre of the entire world at that density. Features smaller than the source can represent cannot be guaranteed; this is a known resolution limit.

## 2. Hierarchical source representation

Build a sparse, spatial hierarchy over the source field (an adaptive octree or equivalent 3D hierarchy). A node describes a cubic source-space volume and carries compact metadata:

- source-space bounds and hierarchy level;
- conservative minimum/maximum density interval;
- whether the interval can contain a solid/air zero crossing;
- conservative gradient/curvature or approximation-error bounds;
- material/flag summary where relevant;
- source revision and child/leaf residency state.

Large homogeneous volumes remain represented by a small number of coarse nodes. Only nodes that may contain a surface, a relevant feature, edited data or unresolved source variation are subdivided.

**Never decide that a node is empty from its eight corner signs alone.** A tunnel, thin shell or detached object may exist entirely inside it while all corners have the same sign. Empty-space rejection must be conservative: prove that the density interval excludes zero, or subdivide. For procedural noise and composed SDF operations, compute safe interval/Lipschitz bounds or use conservative feature bounds. When the system cannot prove a region empty or sufficiently smooth, it refines that region.

The hierarchy is a cache/index over the canonical field, not a second source of terrain truth.

## 3. Choose resolution from two independent requirements

Each potentially visible node is refined using both **screen-space demand** and **local feature complexity**.

### Screen-space demand

Estimate how large a source-space deviation appears on screen. With the current perspective projection:

`pixelsPerMeter ≈ viewportHeight * focalLength / (2 * viewDepth)`

`screenErrorPixels ≈ worldErrorMeters * pixelsPerMeter`

Use the actual camera projection and viewport, not a hand-written distance band. Refine until the conservative projected geometric error is below the configured pixel budget (initial target: 0.5–1 pixel). A small near object can therefore receive fine data; a large distant object can still receive refinement when its silhouette or shape would otherwise visibly change.

### Feature-complexity demand

Screen error alone is insufficient. The source may contain a narrow ridge, cave passage, arch, cliff edge or detached component. Refine based on conservative density range, topology possibility, gradient variation, curvature and minimum feature thickness.

A practical target cell width is bounded by both conditions:

`cellWidth <= min(screenSpaceCellLimit, featureCellLimit, finestSourcePitchLimit)`

The screen-space limit determines how accurately the surface must be represented at this view. The feature limit prevents the algorithm from erasing real geometry just because it is far away. A node with uncertain topology is refined regardless of its distance.

The result is spatially non-uniform detail: a broad, smooth plateau can use few coarse cells while a much smaller fractured ridge or tunnel entrance gets many fine cells.

## 4. One adaptive surface, not overview/detail replacement

All visible geometry must be produced from the same adaptive hierarchy:

- no separate 6 m overview surface;
- no local high-resolution mesh that replaces a different far-world mesh;
- no camera-distance toggle between independent geometry sources;
- no shader clipping that hides one complete mesh under another;
- no gaps while refinement is loading.

Use an adaptive isosurface extractor (for example, balanced-octree Dual Contouring with feature-aware vertex placement) that consumes the hierarchy and emits one coherent surface. Surface Nets may remain for uniform leaf regions, but transitions between unequal cell widths must be explicitly stitched by the adaptive mesher.

Balance neighboring leaves (for example, a 2:1 size constraint) and generate transition faces from shared source samples. Neighbouring nodes must agree on sample values, edge intersections, vertex ownership and material selection. Do not patch T-junctions with arbitrary skirts or hide cracks using the far mesh.

The renderer draws ready visible surface patches from this one representation. When a refined patch is not ready, retain the previous valid patch or parent representation for that same hierarchy region; do not draw both over one another, and do not expose a hole. Parent data is a temporary fallback in the same tree, not another independently sampled terrain source.

## 5. Optimize source evaluation and storage

The main optimization target is the cost of discovering, evaluating and retaining useful source information:

1. **Lazy source pages.** Evaluate base density only when a hierarchy node, ray, edit or visible patch needs it.
2. **Sample reuse.** Within a node build, read each source sample once and reuse it for classification, gradients, material/flag lookup and meshing.
3. **Hierarchical summaries.** Cache conservative density ranges and feature/error bounds so homogeneous empty/solid volumes can be skipped without evaluating every finest sample.
4. **Procedural evaluation reuse.** Share warp/noise terms inside a page; skip procedural branches whose conservative spatial bounds cannot intersect that page.
5. **Sparse edits.** Keep edited samples in immutable/copy-on-write pages. An edit invalidates only the affected hierarchy ancestors/descendants and neighbouring surface patches required by the mesher halo.
6. **Demand-driven residency.** Prioritize visible nodes by projected error and visibility; retain nearby nodes for camera motion and brush use; evict cold derived caches without changing the source.
7. **Persistent GPU cache.** Re-upload only when a patch's geometry hash/revision changes. Camera movement alone must not rebuild or upload unchanged geometry.
8. **Bounded asynchronous builds.** Workers consume immutable source snapshots, use generation IDs, and publish completed results without blocking the render thread. A stale result may be used only as a valid same-region fallback until its replacement is ready.

A 1.00 m full-world dense density array would require roughly 4.0 GiB for 16-bit density alone. Do not allocate it. Preserve procedural base evaluation and sparse edits; use hierarchy summaries and demand-driven source pages.

## 6. Current implementation status

The current branch has moved beyond the earlier overview/detail transition:

- the authoritative source lattice is 1.00 m on X/Y/Z;
- the active scene does not submit a separate 6 m overview mesh;
- render work is split into 8 × 8 × 8-cell cubes (8 m per side) across all three axes;
- `TerrainWorldScene` schedules potential surface tiles across the entire world; camera frustum and distance affect build order only, while the Vulkan renderer submits every resident terrain tile;
- `TerrainSourceHierarchy` compresses homogeneous source volumes before extraction, with a 1 m minimum leaf interval;
- `TerrainAdaptiveChunkMesher` is still experimental and has not yet passed full watertight/manifold validation;
- `TerrainChunkMesher` remains the uniform 1 m reference/fallback for one bounded tile.

The source API is a fixed 1.00 m integer lattice; arbitrary sub-1 m features cannot be represented. The adaptive tree can use larger cells in smooth areas but must retain that source limit for narrow geometry.

## 7. Migration plan

1. Define node metadata and conservative density/feature bounds for the existing procedural field and sparse edit pages.
2. Build a hierarchy classifier that can safely prove a volume empty/smooth or request subdivision. Validate it against caves, narrow passages, cliffs and detached solids; uncertain nodes must refine.
3. Implement a 3D adaptive hierarchy with a 2:1 balance rule and explicit neighbour/transition ownership.
4. Implement adaptive surface extraction and transition faces. Compare its output against the existing finest 1.00 m uniform mesher on bounded test volumes.
5. Add projected-error selection using the actual Vulkan camera projection. Keep feature/topology constraints independent from camera distance.
6. Integrate asynchronous patch builds, generation tracking, persistent CPU/GPU caches and sparse edit invalidation.
7. Switch the renderer to the single adaptive tree. Remove the 6 m overview/detail replacement path only after the adaptive tree can cover all visible surfaces.
8. Verify no lost caves/overhangs/thin ridges, no T-junctions/cracks, stable brush/raycast coordinates, no holes during streaming and no uploads for unchanged geometry.

## 8. Acceptance criteria

- Every visible feature that is representable by the source and exceeds the projected feature/error budget is retained.
- Smooth, low-information volumes require substantially fewer source evaluations and render vertices than complex areas of comparable size.
- Internal caves and detached solids are discovered even when coarse node corners have identical density signs.
- Moving the camera changes requested precision and residency, not the authoritative terrain shape.
- Adjacent adaptive patches are watertight and use shared sample coordinates.
- Edits update only affected source pages, hierarchy summaries and surface patches.
- The old 6 m overview builder is absent from the active rendering path.
- Unchanged geometry retains its CPU/GPU cache and is not uploaded again.
