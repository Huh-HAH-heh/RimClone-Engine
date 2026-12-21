# Persistent terrain LOD bake cache

## Purpose

The active Transvoxel LOD selection remains camera-driven and asynchronous. This cache stores completed node geometry on disk so revisiting the same world does not repeat source sampling, Transvoxel extraction or CPU mesh optimization for nodes that were already built.

The bake is derived data. `TerrainWorldData` remains the only authoritative editable source and must still be saved by the world-save system. The bake never replaces SDF storage or gameplay state.

## Runtime flow

1. On scene start, the existing coarse-bootstrap selection is requested first. Its nodes can be loaded from the previous bake and published through the same root-group/Transvoxel seam rules already used by the live path.
2. Each selected node computes a deterministic source fingerprint. A matching bake request is queued without capturing a `TerrainTileSnapshot`.
3. A worker loads the packed CPU surface packet and the already optimized GPU vertex/index/range/meshlet payload. This skips SDF snapshot capture, Transvoxel meshing and meshoptimizer.
4. A cache miss captures the immutable source snapshot and uses the normal worker build path. The completed result is queued for background persistence.
5. Empty nodes are also persisted as small tombstones. Air-only regions are not repeatedly sampled.
6. Camera movement continues to refine or merge nodes. Existing atomic root publication keeps coarse coverage active until the replacement roots, including their transition dependencies, are ready.
7. Brush edits change the fingerprint only for nodes whose source pages intersect the node or its Transvoxel halo. Stale bakes remain harmless on disk but cannot be selected by the new fingerprint.
8. The write worker drains on scene disposal. Each record is written to a temporary file, flushed, then atomically renamed.

A cache hit still uploads the prepared arrays into fresh Vulkan allocations after process startup: Vulkan handles and VMA allocations are process/device resources and are not persisted. The expensive CPU geometry preparation is skipped.

## Identity and invalidation

Each bake identity includes:

- world dimensions, origin, base source revision, 1 m sample spacing, storage-page size and density quantization;
- the LOD node coordinates and level;
- its Transvoxel transition mask;
- the content hashes of edited 16³ source pages intersecting the node plus the mesher halo;
- cache format version and chunk-cell size.

Unedited procedural nodes are fingerprinted in constant time. Nodes affected by stored pages hash only the nearby page contents, not the whole world dictionary. Block hashes include density, material and flag channels, so edits to any of those channels invalidate the corresponding nodes.

Bump `LodBakeBaseFieldRevision` whenever the procedural density/material source semantics change. Bump `TerrainLodBakeStore.FormatVersion` when the serialized payload or mesher topology contract changes. If worlds gain seeds, biome definitions, map IDs or other generation inputs, include them in `GetLodBakeWorldFingerprint` before allowing worlds to share a cache.

## Bounds and failure behavior

- Bake writes use a bounded channel and a 128 MiB pending-byte budget. When full, a result remains usable for the current session but may be rebuilt on a later visit.
- Individual bake files are limited to 512 MiB and validated before allocation.
- The cache is pruned toward 3 GiB after it exceeds 4 GiB.
- A missing, unreadable or invalid file is treated as a cache miss; the normal snapshot/mesher path remains the fallback.
- If the cache directory is not writable, baking is disabled for that process and terrain generation continues normally.
- The cache lives in the user's local application data directory, separate from source saves and the Git repository.

## Cold and warm visits

A first visit to a never-baked map still has to generate its initial coverage. The generated coarse coverage is saved incrementally, and detail nodes are saved as the camera first requests them. Subsequent visits can display the already baked coarse world immediately as node files are loaded, then reuse previously explored detail while generating only missing or invalidated nodes.

No fixed startup-time or FPS improvement is claimed before local build, disk-I/O profiling and Vulkan runtime validation. The cache is designed to remove repeated CPU source sampling/meshing work, not to eliminate first-time map generation or Vulkan buffer uploads.
