# Camera-driven volumetric terrain LOD

**Branch:** `feature/adaptive-source-grid`  
**Status:** Runtime path connected to Vulkan; implementation is not yet locally compiled or profiled on the target PC.

## Data model

The authoritative world remains one sparse 1 m signed-distance field (SDF) in `TerrainWorldData`. LOD does not rewrite or downsample that source storage. It creates derived surface geometry from the same field at 1, 2, 4, or 8 m sample intervals.

The selector covers the complete finite world. Distance changes geometric detail, not world residency. Frustum culling is a draw-submission optimization only; it does not discard nodes or source data.

## LOD selection

- Full-world octree; default node size is 32 source cells and the maximum level is 3 (1/2/4/8 m).
- The selector measures source-field interpolation error at 27 interior probes against trilinear interpolation of the node corners. That error is projected into pixels using the camera projection.
- The field-error estimate is cached per node and source revision. An edit invalidates the cache for the next source revision.
- A 0.7/1.2 hysteresis band avoids rapid split/collapse oscillation. The previous split-node set is rebuilt from retained leaves after topology changes, carrying its state between selections.
- Camera movement does not trigger a full-world octree traversal. The selector derives an influence radius from the largest cached non-feature interpolation error and reevaluates only split nodes and leaves whose bounds can cross the hysteresis thresholds between the old and new camera positions. Feature-forced branches remain untouched while the source revision is unchanged.
- If no candidate changes topology, the selector reuses the previous command array, command set and node lookup by reference without rebuilding or sorting the full-world snapshot.
- Neighbouring leaves are balanced to a maximum 2:1 ratio. Coarse transition faces use the Transvoxel transition-cell tables.
- Stored/edited pages, known cave shapes and authored cliff features independently cap the permitted LOD at 0 (1 m).

The interpolation probes are a practical error estimator, not a mathematical upper bound. Narrow features that fall between probes must be preserved by the feature-protection rules. Additional validation is needed for arbitrary procedural field features.

## Asynchronous selection and publication

- Camera-driven selection runs on one persistent background worker, never in the render loop.
- The worker reads a cached immutable source snapshot for one world revision. Storage blocks are copy-on-write; edits publish a new snapshot, while in-flight workers keep the previous blocks alive until their request completes.
- Camera requests use a one-item drop-oldest channel. If the camera moves while a traversal is running, intermediate requests are coalesced and the newest camera is processed next.
- The worker also publishes the command lookup set, a node-to-command spatial index and an order-independent topology signature. The render thread does not rebuild these full-world indexes.
- Cache retirement from superseded selections is incremental (bounded to 256 old commands per frame); readiness is a counter, not a scan over the world command list.
- Results are accepted on the main thread only when the source revision and maximum LOD still match. Until then, the previous complete world cover remains active.
- Brush edits submit a local selection request on the same persistent selector worker. The selector retains the current octree leaves, invalidates interpolation-error and feature-LOD cache entries only around the merged dirty AABB, and re-evaluates only intersecting subtrees.
- Local edit requests bypass the 250 ms camera-selection throttle. The selector's one-item `DropOldest` channel coalesces consecutive brush revisions so the worker finishes its current pass, then processes the newest source snapshot instead of accumulating a queue of obsolete strokes. Camera-only incremental selection retains its throttle.
- The local selection region includes a one-root halo because edited storage pages can affect the feature-LOD constraint of neighbouring ancestor nodes. Nodes outside that region retain their existing LOD decisions.
- Local 2:1 balancing samples every minimum-size face cell of changed leaves, discovers adjacent leaves in the retained octree and splits only coarse neighbours that would violate the Transvoxel 2:1 rule. Transition masks are then regenerated against the complete retained leaf set.
- The selector republishes the complete ordered command/index snapshot, but does not traverse the whole world SDF or recalculate field error for untouched leaves. The coordinator reuses unchanged packet metadata and only rebuilds nodes whose sampled bounds plus mesher halo intersect the edit, plus nodes added/removed by local balancing.
- Same-topology edits invalidate only the affected mesh packets. If a rebuilt node has the same physical geometry hash as its active resident mesh, the coordinator reuses the old renderer key and Vulkan keeps the existing VMA buffers; it does not allocate or upload a replacement. A new staging key is used only when the geometry hash changes. Unaffected GPU buffers remain active until the replacement subset is ready, then the active coverage is swapped.
- Consecutive brush samples merge into one pending dirty AABB at the bounded selection cadence. Local selection may run while earlier edit packets are still pending; missing work is retained and coalesced. Superseded in-flight jobs are rejected by source version, and only the newest source snapshot is published.
- A full selection is used for initial coverage, projection or maximum-LOD changes, or a source revision that cannot be represented by a local edit. Ordinary camera movement uses the incremental candidate path above.
- Ready LOD mesh packets are handed to Vulkan at no more than eight per frame. Their CPU vertex/index conversion and BRUTAL MeshOptimizer passes are completed inside the meshing workers; the render thread performs VMA allocation, memory copy/flush and publication only. Replaced/removed VMA buffers are retired after the frame fence, with at most 16 old chunks destroyed per frame; shutdown drains the remainder after device idle.
- The HUD reports the last background selector duration and its completed-run count.

### Dynamic brush preview path

- The committed SDF edit is built on a background task against a copy-on-write world fork. Only changed storage pages are published into the authoritative field.
- Temporary Paint preview is computed from immutable active surface packets on a separate background task. It never mutates canonical SDF data. Geometry-changing packet-local vertex preview is disabled because it can displace shared boundaries inconsistently. Base SDF packets are uploaded first; the preview worker then captures the active draw list, including newly published same-key replacements.
- Preview batches carry brush, draw-list and resident-mesh generations. A batch is discarded in full when any generation changes; per-packet base-reference and visual-hash checks protect the final upload against late or duplicated work.
- The preview worker uses the latest immutable brush-edit snapshot. Results are accepted only while the target renderer key still owns the same base packet and the current visual geometry hash still matches the captured hash.
- Preview packets skip the overdraw optimization stage because they are transient. The committed LOD mesh still receives Vertex Cache, Overdraw and Vertex Fetch optimization in the LOD worker.
- After the previous frame fence signals, the render thread publishes at most eight Paint preview replacements. Old VMA buffers remain visible until their replacement is installed and are retired after a later fence.
- Raise/Lower/Carve/Fill/Flatten/Smooth do not deform individual mesh packets during preview. Their geometry changes become visible after the SDF remesh and atomic publication of affected neighboring roots. This avoids packet-local seam tears; the brush cursor still previews the affected area.

## Runtime coverage

The active Vulkan path uses `TerrainLodBuildCoordinator` and the Transvoxel worker pool.

- A coarse full-world cover is built first, then the camera-selected cover is prepared while the coarse cover remains visible.
- Snapshots are captured in a bounded per-frame time budget and submitted to a fixed worker pool. The runtime scene configures a 96-item request/completion capacity.
- The coordinator retains geometry metadata (hash, vertex/triangle counts and renderer key), not the full CPU mesh packet cache. A completed worker result temporarily carries both the surface packet and its prepared GPU vertex/index arrays until the render thread uploads it. Missing geometry is tracked by command, so a local edit does not reset the cursor to the beginning of the complete command list.
- Newly built meshes are uploaded under staging keys. A 14-bit packet generation in the LOD renderer key keeps replacements separate from the currently visible version of the same node, independently of the topology revision.
- Selected coverage is published per root volume as soon as every command in that root has cached geometry (including empty nodes). Roots that are not ready keep their previous active geometry; a slow distant root no longer blocks a changed/ready root from updating. The active draw-key list can temporarily contain complete roots from the old and current selection until all roots converge.
- The coordinator compares the locally selected command set with the previous set and invalidates only removed or source-overlapping nodes (including each node's stride-scaled mesher halo). Geometry metadata and VMA buffers for unaffected commands remain reusable. Same-topology edits still trigger a packet-generation coverage swap.

A failed node build is retried once. A persistent failure leaves the previous coverage active; the error is exposed in the Performance settings panel.

## GPU representation

- GPU vertex data is position + normal only: 24 bytes instead of the previous 36-byte position + normal + color layout.
- Material colors are selected per material index range, so vertices are no longer duplicated solely because adjacent triangles have different materials.
- GPU indices are 16-bit when a node has at most 65,536 vertices, otherwise 32-bit.
- Triangle wireframe uses the same vertex buffer and a compact indexed edge list. It no longer expands every edge into standalone vertex data.
- The renderer retains only packed CPU index arrays to regenerate wireframe data later; full CPU position, normal, material and flag packets are released after upload.
- Each LOD node has tight world-space bounds. The renderer can skip draw calls outside the camera frustum without removing their residency.

The Vulkan renderer currently keeps a VMA vertex/index buffer pair per selected LOD node. A shared multi-page GPU arena and multi-draw/indirect submission are possible further optimizations, but are not part of this change.

## In-game settings

**Settings → Terrain:**
- Maximum LOD level (2/4/8 m coarsest step).
- Target projected error in pixels.
- Frustum culling on/off.
- Maximum snapshots/nodes captured per frame.
- Snapshot capture time budget per frame.
- Worker count (applied after restart).
- Triangle wireframe on/off.

**Settings → Performance** reports LOD node distribution, projected error estimate, pending captures, worker queue depth, worker count, CPU metadata, GPU vertex/index payload and retained compact CPU index memory.

Values are persisted in `engine-settings.json`; schema migration adds defaults for existing installations.

## Current validation and remaining work

The repository test program includes:
- Transvoxel table dimension checks;
- full-world selector coverage and 2:1 balancing;
- a synthetic plane with multiple transition faces;
- one coarse/fine +X seam edge-incidence test;
- sparse edited-storage LOD protection;
- local LOD reselection around an edited storage page, asserting fewer visited roots than a full-world pass, retained distant roots and 2:1 balancing;
- camera-local LOD updates, asserting unchanged command-buffer identity for distant movement, local refinement on approach and merging on retreat;
- packet adapter hash and renderer-key checks.

These tests have not been run in this environment because the .NET SDK is unavailable here. They do not yet cover every transition case/orientation, multi-face corner intersections, closed cave/tunnel manifolds, concurrent editing during builds, or target-GPU frame time. Run the terrain test project and the full engine build locally before merging.

## Transvoxel licensing

The lookup-table data retains the upstream Transvoxel MIT attribution. See the notices in `ThirdParty/Transvoxel/`.
