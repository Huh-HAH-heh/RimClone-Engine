# Camera-driven volumetric terrain LOD (experimental)

**Branch:** `feature/camera-driven-terrain-lod`  
**Status:** CPU selector and Transvoxel extraction prototype added; not yet connected to the active Vulkan draw path. Build, manifold, and target-PC validation are still required.

## Goal

Keep the complete finite world represented at every camera position while adapting surface sampling density to projected screen error. Distance controls representation, not world residency: no root or leaf is removed because it is far away or outside the camera frustum.

The source remains the single authoritative `TerrainWorldData` field at 1 m. Coarser meshes sample that same field at 2, 4, or 8 m intervals; they do not introduce another terrain generator.

## Current prototype

- `TerrainLodSelector` walks all roots covering the world. The initial chunk size is 32 source cells and the maximum level is 3 (1/2/4/8 m cell stride).
- A perspective screen-error estimate chooses splits. A 0.7/1.2 px hysteresis band prevents repeated splitting and collapsing at one threshold.
- Neighbouring leaves are balanced to a maximum 2:1 size ratio before transition masks are generated.
- `TerrainLodTransvoxelMesher` contains the regular-cell and transition-cell extraction paths.
- The original Transvoxel case tables are stored in `TerrainLod/TransvoxelDataTables.cs` and licensed notices are in `ThirdParty/Transvoxel/`.
- `TerrainWorldData.CaptureLodChunk` creates an immutable source-page snapshot with a stride-scaled halo.
- `TerrainLodBuildCoordinator` captures a bounded number of nodes per update, skips redundant octree selections until the camera moves 0.5 m or projection changes, and accepts completed work when the node/mask is still desired and the source revision is unchanged.
- `TerrainLodMeshWorkerPool` uses bounded request and result channels and a fixed number of persistent workers; each worker reuses one regular/transition mesher for whole-node jobs and checks the immutable active-node set before starting stale queued work.
- The coordinator captures at most eight nodes per update by default, does not allocate snapshots when the request queue is full, caches completed packets by node + transition mask + source revision, and retries one failed node once.
- Stored/edited pages, known cave shapes and the authored cliff cap the permitted LOD at 0 (1 m). Edited-page checks use the existing ancestor index rather than scanning every storage page for every candidate.
- `TerrainLodPacketAdapter` maps the resulting packets to the existing `TerrainSurfacePacket` contract and reuses the already-computed geometry hash.

## Screen error

The selector estimates the screen-space deviation from the maximum LOD cell stride:

`projectedErrorPx = worldErrorMeters * (viewportHeight / (2 * tan(verticalFov / 2))) / distanceToNode`

The current geometric error estimate is half a source-cell stride. It is a conservative distance-driven starting estimate, not a measured curvature bound. Fine-feature protection is independent of this estimate.

The next required accuracy improvement is to estimate interpolation error from the source field at representative cells (or reuse the hierarchy's sampled error data) and cache that error by node + world revision. The 0.7/1.2 px hysteresis and 2:1 balancing must remain.

## Seam contract

A coarse node bordering finer nodes owns its transition face. The regular mesh applies the same secondary vertex shift as the transition sheet. The transition sheet uses the fine neighbour's half-stride face samples, so coincident boundary positions are derived from identical integer source coordinates.

The current tests exercise full-world root coverage, 2:1 balancing, table dimensions, a synthetic plane with four transition faces, and one coarse-to-fine +X seam by checking edge incidence. These are targeted regression checks only; they do **not** prove full closed-manifold topology for all 512 transition cases, all six face orientations, corners where three transition faces meet, caves, or arbitrary edits.

Before enabling this path in Vulkan, add:
1. Every single transition case and all six face orientations.
2. Edge/corner combinations of two and three transition faces.
3. Closed sphere/cave/torus fields with undirected edge incidence exactly two.
4. Fine/coarse neighbour pairs with zero boundary cracks and no duplicate faces.
5. Material/flag equality along the transition sheet.
6. Camera motion that changes LOD while the source revision stays unchanged.

## Runtime integration still pending

The working renderer currently stores `GpuChunk` by `TerrainChunkCoord` and submits all resident packets. The experimental LOD packets use `TerrainLodNodeKey`, so the runtime needs a separate keyed residency layer and an atomic coverage swap:

- keep the old parent mesh visible until every selected descendant covering that parent is ready;
- keep the old fine descendants until the replacement parent is ready when coarsening;
- publish an entire replacement coverage group at once, never draw parent and children over one another;
- queue immutable snapshots into a small fixed worker pool (one complete LOD node per work item), not nested microtasks;
- reuse existing packets by node + transition mask + source version; upload only changed geometry;
- retire replaced Vulkan buffers after the frame fence, with one batched retirement pass rather than one fence wait per node.

Do not turn on the experimental renderer until those coverage and topology checks pass. The regular 1 m Vulkan renderer remains the active path on this branch.

## Licensing

The lookup-table data was adapted from the MIT-licensed Transvoxel C# translation and preserves Eric Lengyel's 2009 table attribution. See the two MIT notices in `ThirdParty/Transvoxel/`. No Unity runtime dependencies are included.
