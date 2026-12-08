# Terrain pipeline — implementation contract

**Implementation:** RimClone.Engine/Terrain + RimClone.Engine/Graphics  
**Renderer:** BRUTAL Vulkan 1.3  
**Current source pitch:** 0.20 m isotropic

## 1. System boundary

The terrain source is authoritative. Surface packets and Vulkan buffers are derived caches and can be recreated from the source.

~~~text
TerrainSourceField
  procedural base + sparse 3D edit bricks
          |
          | CaptureSnapshot()
          v
TerrainSourceSnapshot
  immutable view at one source revision
          |
          | Build(chunk)
          v
TerrainChunkMesher
  Surface Nets, fixed native sampling step
          |
          v
TerrainSurfacePacket
  positions / normals / indices
  MaterialId[triangle] / Flags[triangle]
          |
          | material grouping
          v
TerrainGpuMeshAdapter
          |
          | changed packet only
          v
VulkanTerrainRenderer
  persistent VMA vertex buffer per tile
          |
          v
Vulkan draw + depth test
~~~

## 2. Authoritative source field

The signed scalar convention is:

- density > 0: solid;
- density < 0: air;
- density = 0: boundary.

The source grid is 0.20 m on X, Y and Z. Density is quantized in edit bricks; material IDs use ushort and remain independent of density.

The initial source does not allocate a dense 3D world array. The procedural base sampler evaluates the untouched terrain. Editing publishes a copy-on-write dictionary of 16³ bricks. Each touched brick carries density/material arrays with presence masks, so an unset entry falls through to the procedural base and an explicit zero remains distinguishable from no override.

The demo base is deliberately small and deterministic: rolling ground, a horizontal tunnel and a 3D bridge made from implicit boxes. The field dimensions are 64 × 32 × 64 cells (12.8 × 6.4 × 12.8 m).

## 3. Immutable snapshots and edits

CaptureSnapshot() retains the current published brick dictionary. A writer never mutates a published brick or dictionary: it copies the dictionary and clones each touched brick once, applies all sample changes, then publishes the new dictionary and increments the source version.

The initial brush operations are:

- CarveSphere: subtracts an analytic sphere from the positive-solid field;
- PaintSphere: writes a material override only for solid samples and leaves density unchanged.

Both operations return inclusive changed sample bounds. A material-only change still changes the packet attribute hash, but should not change positions or normals.

The current demo permits one edit/build transaction at a time. This is a deliberate correctness boundary while the first worker path is integrated.

## 4. Surface extraction

The render tile size is 32³ source cells (6.4 m per side). The mesher reads a two-sample halo around the tile. Adjacent tiles use the same global source samples, and each grid edge has one owning tile. A tile can read halo cells to build the four incident Surface Nets vertices, but it only emits quads for edges owned by its core.

The Surface Nets step is fixed to one source cell. There is no distance-dependent LOD and no QEM decimation. The extracted triangles are the rendered boundary, not a heightmap proxy. The signed field remains authoritative for volumetric queries and future CSG operations.

Each CPU packet contains:

- shared Vector3 positions and normals;
- indexed triangles;
- one ushort MaterialId per triangle;
- one ushort Flags bit field per triangle;
- source revision metadata;
- a geometry hash over positions, normals, indices, material IDs and flags.

The source revision is not part of the hash. If a source version changes but the effective surface payload is identical, the cache reuses the previous packet and the GPU keeps its allocation.

## 5. Dirty rebuild path

The edit bounds are expanded by the mesher halo and mapped to intersecting render tiles. Workers capture the same immutable snapshot and build those tiles. Once all affected jobs complete, the CPU cache compares geometry hashes and returns only changed and removed tiles.

The app loop consumes the completed result on the render thread. The current small demo runs one task per affected tile and has a single-edit gate. This must be replaced by a fixed worker pool with a bounded/cancellable queue before scaling to a large map.

No worker creates or destroys Vulkan resources.

## 6. Vulkan resource path

Each tile is converted into a vertex stream grouped by the exact pair (MaterialId, Flags). The groups become draw ranges in one VMA buffer for that tile. The CPU packet retains the indexed geometry; triangle expansion happens only at the renderer adapter boundary.

On replacement:

1. compare geometry hash and return immediately for unchanged data;
2. build the new CPU vertex stream;
3. allocate and upload a replacement VMA buffer;
4. wait for the last submitted frame fence to signal;
5. replace the tile entry and destroy the previous allocation.

The render loop does not upload terrain meshes. Camera rotation and distance are push constants only. A Vulkan depth image and a depth-tested graphics pipeline are part of the first terrain renderer.

The window is still fixed-size. There is one frame in flight and a shared depth image. A replacement or removal waits for the last submitted frame fence, not a device-wide idle. A multi-frame scheduler and per-frame depth attachments are future work.

## 7. Current acceptance scope

Implemented in the demo:

- procedural 3D base field and sparse density/material overrides;
- 20 cm isotropic source pitch;
- 16³ edit bricks and immutable source snapshots;
- 32³ Surface Nets tiles with halo;
- per-triangle material/flag CPU attributes;
- revision-aware CPU packet cache;
- async dirty-tile rebuild for local carve and paint brushes;
- VMA-backed GPU tile buffers with hash-based reuse;
- Vulkan depth-tested drawing and Dear ImGui controls.

Not yet implemented or validated:

- original large RimClone world import (2304 × 2304 m);
- serialization/versioned migration of source edits;
- general CSG library, mesh-to-volume conversion and detachable terrain fragments;
- fixed bounded worker pool, cancellation and backpressure;
- byte-bounded CPU/GPU cache and LRU eviction;
- camera-frustum tile streaming;
- cutaway shader + separately cached section caps;
- fog-of-war mask;
- automated seam/geometry/material regression suite;
- swapchain resize and multi-frame synchronization;
- target-PC performance and edit-to-visible latency measurements.

The source pitch is a finite geometric contract: details narrower than 0.20 m are not guaranteed to survive sampling. Increasing render tessellation cannot recover information absent from the source field.
