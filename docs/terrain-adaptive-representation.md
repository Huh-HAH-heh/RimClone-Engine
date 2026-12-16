# Adaptive density representation and meshing

**Status: first runtime-integrated prototype; not yet build- or topology-validated.** This document records what is currently connected on `feature/uniform-source-resolution-rendering` and what is still incomplete.

## Decision

The authoritative world remains one procedural 3D density field with sparse edit overrides. Rendering no longer has to treat every source sample as a geometry cell.

The pipeline is now:

`TerrainWorldData` → immutable bounded 3D tile snapshot → adaptive density leaves → adaptive surface extraction → indexed CPU packet → persistent Vulkan mesh cache.

The renderer schedules horizontal tiles covered by the conservative camera footprint, then uses a per-column vertical mask to select the exterior surface band plus authored cave/cliff and sparse-edit intervals. Each work item is one 6.4 m cube, so caves and detached solids remain discoverable without making a 100 m vertical column one indivisible mesh job.

The adaptive tree compresses the field **before mesh generation**:

- homogeneous regions become coarse solid/air leaves with one quantized density value;
- only active surface leaves keep eight quantized corner samples;
- smooth surface cells may remain large when the measured interpolation error is below the configured limit;
- curvature, density sign changes, material/flag boundaries, cave/cliff feature bounds and edited storage blocks request local refinement;
- the source remains sampled at 0.20 m, while the minimum generated surface cell is four source intervals (0.80 m), reducing triangle density without downsampling the authoritative field.

This is not camera-distance LOD and not triangle decimation after mesh construction. The renderer receives fewer triangles because the intermediate field contains fewer active surface cells.

## Source and reconstruction

`TerrainWorldData` remains the only editable authority:

- procedural density comes from `TerrainDensitySource`;
- imported and edited density/material/flag channels remain sparse overrides;
- the world has one coordinate system and one global origin;
- absent data is evaluated procedurally; no full dense world array is allocated.

The scalar generator still evaluates its canonical lattice at `TerrainGrid.SampleSpacingMeters = 0.20 m`. Adaptive geometry currently has a minimum interval of four source samples (`AdaptiveMinimumLevel = 2`), or 0.80 m. Source samples are not resampled or discarded; adaptive leaves group them before meshing.

## Adaptive leaf data

`TerrainSourceHierarchy.Build` traverses the same fixed world-root for every tile. Node addresses and classification bounds are global and independent of the tile query. Sparse edited-block occupancy is shared by immutable snapshots through a cached ancestor index, so an edit outside one tile's local page window cannot make its neighbour choose a different refinement path. Each tile only limits which global nodes it visits.

Each leaf has compact metadata:

- global node origin and dyadic level;
- classification: `ProvenSolid`, `ProvenAir`, `SurfaceCandidate` or `Uncertain`;
- refinement flags;
- one quantized density scalar for a uniform solid/air leaf, or an index into a separate array of eight quantized corner values for an active surface leaf.

Uniform leaves do not allocate eight dummy corners. The corner array contains payload only for leaves that can contribute to the zero surface.

The current estimator samples the eight corners and the interior points of a 3×3×3 probe lattice. It compares the procedural density against trilinear interpolation, measures maximum probe error, and detects sign and material/flag changes. Current runtime parameters are:

- maximum interpolation error: 0.35 density units/metres as presently named in the code;
- adaptive minimum level: 2, allowing four source intervals (0.80 m) at the detail floor;
- cave/cliff probe span: 16 source intervals before a node can be collapsed after feature probing;
- per-tile node budget: 32,768.

These are starting values, not benchmark-tuned constants. The reported maximum error is the maximum of the sampled probe differences, **not a mathematically proven error bound over every point inside the node**.

### Conservative rejection and feature safety

The broad global bounds can immediately reject clearly uniform lower-solid and upper-air regions. Nodes near caves, the authored cliff, edited blocks or the potential surface band are treated conservatively.

The cave/cliff activation regions are currently broad bounds, not exact capsule/ellipsoid intersection tests. The builder probes those areas before collapsing them. Edited storage blocks force refinement because an imported/edited detail must not be inferred away from the procedural source.

A future pass should replace the broad cave/cliff gates with exact per-feature bounds and add adversarial tests for thin walls and fully enclosed detached solids. The current 3×3×3 probe lattice is a practical estimator, not a formal proof against arbitrary sub-probe features.

## Adaptive surface extraction

`TerrainAdaptiveChunkMesher` now consumes the adaptive leaf set instead of running the uniform Surface Nets mesher for every ordinary tile.

It creates one dual-style vertex for each leaf whose eight corners cross the zero surface. Sign-changing primal edge segments connect adjacent surface leaves into triangles/quads. Tile boundaries no longer force a strip of minimum-size leaves: neighbouring tiles traverse the same globally aligned hierarchy in their shared query halo, while each tile owns only its lower-origin edge segments. Repeated dual vertices in mixed-size edge rings are collapsed before triangulation. If the node budget is exceeded, only this bounded 6.4 m 3D tile falls back to the uniform reference mesher rather than silently dropping uncertain geometry. It no longer rebuilds an entire 100 m vertical column.

This is an **experimental adaptive dual-vertex mesher**, not yet a complete Manifold Dual Contouring implementation:
- it currently averages edge crossings rather than solving a QEF;
- mixed-size connectivity has not yet passed watertightness/manifold tests;
- multiple disconnected surface components inside one leaf are not fully represented;
- seam ownership and winding need the local synthetic-field test suite.

Do not treat the current prototype as proof that caves, thin walls and arbitrary edits are crack-free. The uniform `TerrainChunkMesher` remains available as a reference and fallback.

## Streaming and cache behaviour

The previous startup path could submit up to 400 tiles as one indivisible batch (5×5 horizontal tiles × the full vertical range). No packet was applied until the entire batch completed.

The scene now:
- captures selected 3D tile snapshots in bounded per-frame slices (up to 512 captures / 1.5 ms per frame), restarting the capture if the world revision changes;
- meshes the completed set in parallel with a bounded worker count and publishes its packets together, rather than submitting one 16-tile batch at a time;
- derives the active X/Z window from camera distance and pitch, with a quantized radius;
- keeps editor-hit position out of terrain residency selection;
- builds a per-column vertical mask instead of enqueueing every Y layer;
- selects the exterior surface band from a 5×5 grid of base-height probes at 1.6 m spacing with a 1.6 m safety margin; the mesher's 0.4 m halo is added independently;
- adds independent cave and cliff vertical intervals from their authored spatial bounds;
- adds sparse-edit vertical occupancy, including neighbouring tile layers at storage-page seams;
- caches procedural column selections in a bounded 65,536-entry FIFO cache, large enough for the reported 54,289-column window;
- prioritizes the local surface layer, then visits other selected feature/edit layers;
- invalidates only 3D tiles intersecting the edit halo;
- records vertical candidate reduction, per-frame capture progress and capture span, hierarchy-build, mesh-build and density-cache timings;
- keeps generation checks, immutable worker snapshots and the geometry-hash GPU upload skip.

The vertical selector is a broad phase for the current authored field, not a replacement for density classification. It samples the base height field on a 5×5 grid across each 6.4 m column, keeps a 1.6 m interpolation-safety margin, and adds the 0.4 m mesher halo when converting the range to vertical tiles. Cave, cliff and sparse-edit ranges are admitted independently. Any new procedural feature outside those authored bounds must extend the selector before it can be safely culled.

The bounded procedural base-density page cache remains 512 pages (16³ samples/page, approximately 8 MiB of integer payload). It is a reuse cache, not the adaptive field itself. Eviction may cause procedural samples to be computed again; it must not change density results.

The adaptive hierarchy is still traversed transiently per tile and discarded after packet extraction; it is not yet a persistent global octree. During one window build, a thread-safe single-evaluation cache shares classification and probe results for unedited global nodes at least 12.8 m wide, avoiding repeated evaluation of ancestors traversed by neighbouring tiles. Fine nodes and per-tile leaves are still rebuilt locally. Procedural samples outside a tile's local block window also use the shared immutable base-density page cache. Source version is part of the cache key, so edits cannot reuse an old node evaluation. GPU buffers remain persistent and are not re-uploaded when the geometry hash is unchanged.

## Diagnostics

The Performance panel now reports the last completed adaptive batch:

- generated nodes and leaves;
- uniform solid/air leaves and surface leaves;
- stored surface-corner values versus dense-equivalent sample count;
- maximum observed interpolation-probe error;
- number of tiles that fell back to uniform meshing.

The stored-corner ratio is a payload comparison only. It does not include node metadata, dictionaries, list capacities, object headers, temporary stacks, CPU mesh packets or GPU buffers. It must not be presented as total process-memory reduction.

Per-tile meshing logs include snapshot capture, hierarchy, mesh time, generated nodes, leaves, node-budget fallback count and triangle count. Batch logs include density-cache misses, evictions and computed samples. Vulkan logs record CPU terrain-command recording time separately from upload conversion and fence waits. These are CPU-side timings; GPU execution time still requires Vulkan timestamp queries.

## Validation still required

The code has been connected on the feature branch, but a local .NET build and test run are still required. The validation suite should be extended to cover:

1. A plane/plateau: very few large surface leaves and substantially fewer triangles than the uniform reference.
2. Curved surfaces and sharp ridges: increasing refinement as interpolation error rises.
3. Caves whose parent-node corners have the same sign: the interior probes and feature bounds must preserve the opening.
4. Thin walls and detached solids fully enclosed in coarse nodes.
5. Material and flag boundaries: no averaging or losing surface attributes.
6. Adjacent tiles at mixed resolutions: identical shared-window leaf keys, no cracks, T-junctions, duplicate faces or inverted transition polygons. A seam-key regression is now in the harness; full manifold validation is still pending.
7. Connected-component count and boundary-edge/manifold checks against the uniform reference on bounded crops.
8. Small edits: only affected tiles rebuild; unchanged geometry hashes do not trigger GPU upload.
9. Actual counts and timings: compare triangle count, build time, source evaluations, node payload, CPU packet bytes, GPU vertex/index bytes and fallback count.

Until those checks pass, treat this as an integrated adaptive prototype rather than a production-complete manifold mesher.

## Implementation references

- Ju, Losasso, Schaefer, Warren, **Dual Contouring of Hermite Data** (SIGGRAPH 2002): https://doi.org/10.1145/566570.566586
- Schaefer, Ju, Warren, **Manifold Dual Contouring** (IEEE TVCG 2007): https://doi.org/10.1109/TVCG.2007.1012
- Pujol, Chica, **Adaptive Approximation of Signed Distance Fields through Piecewise Continuous Interpolation** (Computers & Graphics 2023): https://doi.org/10.1016/j.cag.2023.06.020
- OpenVDB `volumeToMesh`: https://www.openvdb.org/documentation/doxygen/namespaceopenvdb_1_1v14__0_1_1tools.html
