# GPU terrain renderer ownership audit — 2026-12-24

Status: source audit; renderer rewrite not yet implemented.
Branch: `feature/gpu-driven-terrain`
Audited HEAD: `ce1dc5e44b3acec70934b282431b983cf313791a`

This document records the actual CPU/GPU ownership boundaries found in source. It supersedes any description that calls the current regular-cell compute path a fully GPU-driven renderer.

## Executive result

The current renderer is a hybrid pipeline, not a GPU-owned renderer. The GPU performs procedural SDF evaluation for a subset of nodes and regular-cell Transvoxel extraction, but CPU code still controls source capture, transition extraction, output allocation, geometry residency, visibility iteration and draw submission. A per-job GPU count is copied back after a frame fence so that CPU can allocate the exact vertex range; the GPU then runs another pass to fill it.

The requested end state is feasible only as a renderer/data-path migration. It cannot be achieved safely by changing a dispatch budget, turning on multi-draw, or allocating a worst-case vertex buffer for every node.

## Verified coupling points

### 1. GPU → CPU → GPU meshing loop

In `TerrainGpuRegularMesher.RecordNext`:

1. The GPU procedural-SDF pass writes the sample block.
2. `_regularCountPipeline` counts active cells and triangles into a host-visible, mapped count buffer.
3. A compute-to-host barrier makes those counters available to the CPU.

In `TerrainGpuRegularMesher.CompleteFrame`, after the matching frame fence:

1. CPU invalidates and reads the count buffer for each job.
2. CPU validates the counts.
3. `TerrainGpuRegularMesh.CompleteGpuCount` allocates the exact vertex range in `TerrainGpuBufferArena`.
4. CPU uploads the indirect command.
5. The mesh is queued again; a later GPU dispatch emits vertices.

This is a real per-job feedback loop. It is the first synchronization boundary to remove. Count, range allocation, and emission must become GPU stages over device-local allocator state. CPU must not receive per-node triangle counts to continue the pipeline.

### 2. GPU regular geometry still uses CPU draw submission

`VulkanTerrainRenderer.Terrain.cs::DrawGpuRegularChunks` iterates `_activeGpuChunks`, checks mesh state, performs CPU frustum tests, binds the vertex range and calls `DrawIndirect(drawCount: 1)` for each mesh.

`DrawGpuRegularWireframeDetails` repeats the same per-mesh CPU iteration for both wire passes.

Therefore GPU-generated vertices do not imply GPU-driven rendering. The CPU still owns the active draw loop and records a separate draw command per regular mesh.

### 3. The indirect culler does not cover the regular GPU meshes

`TerrainGpuDrawCuller` creates groups from CPU-indexed `GpuChunk` vertex/index segments. It does not compact or submit `TerrainGpuRegularMesh` output.

Device selection records `multiDrawIndirect` and `maxDrawIndirectCount`. On the audited device the reported limit was `maxDrawIndirectCount=1`; the current culler is intentionally not created in that case. Merely enabling multi-draw cannot solve this hardware limit.

A compatible path must not depend on multi-draw count greater than one. The renderer needs a common GPU-owned vertex/meshlet stream and a bounded number of GPU-generated page/stream draws, or a capability-gated mesh-shader path with a valid fallback.

### 4. Transition geometry and mesh preparation remain CPU-owned

`TerrainLodTransvoxelMesher.Build` skips regular CPU extraction when GPU meshing is enabled, but it still calls the CPU transition mesher for every active transition face.

`TerrainLodMeshWorkerPool` then calls `TerrainGpuMeshAdapter.Build`, where material range construction, vertex expansion, meshoptimizer passes and meshlet bounds generation occur on CPU. The resulting transition mesh is uploaded as a conventional vertex/index mesh.

Also, `TerrainLodChunkSamples.Capture` only avoids CPU density sampling for the main block when procedural GPU SDF is eligible. Transition face sheets and other ineligible cases still sample CPU source data.

### 5. Current renderer still depends on CPU-owned residency metadata

The CPU LOD coordinator owns the selected command set, packet cache, missing set, capture/retry queues and in-flight generations. The renderer's `_activeGpuChunks`, `_terrainChunks`, retirement queues and draw-group rebuild are CPU data structures.

These structures may remain as a control plane during migration, but they must stop determining per-node GPU work and per-node draw commands. GPU-resident node/page tables must become authoritative for render residency and visibility. CPU updates only changed records and resource-lifecycle policy.

## Resource allocation constraint

A 32³ regular node can theoretically emit up to:

- 32³ cells × 5 triangles/cell = 163,840 triangles;
- 491,520 unindexed vertices;
- 13,762,560 bytes at the current 28-byte vertex stride.

Allocating that worst-case range per node would be catastrophically wasteful at tens of thousands of selected nodes. The prior undersized fixed-capacity shortcut is not acceptable either.

Output allocation must be GPU-managed, bounds-checked and reclaimable. Overflow must leave the previous complete coverage active; it must never publish a partial or falsely empty node. Geometry ranges must be retired by generation/last-use synchronization and reused without overwriting in-flight draws.

## Target ownership contract

**CPU control plane only:**
- gameplay/world authority and save/load;
- input, camera and brush intent;
- changed source-page uploads and edit commands;
- coarse resource budget and allocation of Vulkan resource pages;
- Vulkan command-buffer submission and rare lifecycle/diagnostic handling.

**GPU render data plane:**
- persistent render-side source pages and page-table lookup;
- density/material/flag evaluation and brush application;
- LOD traversal, refinement, 2:1 balancing and transition decisions;
- regular and transition surface extraction;
- exact output allocation and geometry emission;
- meshlet payload and bounds;
- frustum/backface/occlusion visibility;
- visible compaction and indirect draw generation;
- slice/debug geometry and render statistics.

No per-node geometry count, SDF sample, visible list or meshlet payload may be read back to CPU to advance the render pipeline. Frame fences remain necessary for safe resource reuse, but they are not a geometry-feedback mechanism.

## Migration order and invariants

1. **GPU allocation and extraction transaction.** Replace the mapped per-job count readback plus CPU exact allocation with device-local counters, GPU range allocation and GPU-written indirect arguments. Keep per-job samples alive until the GPU confirms successful emission through an infrequent page-level status path. Handle allocator overflow without losing the old active mesh.
2. **Common GPU output pages.** Pack regular and transition geometry into persistent device-local pages. Each mesh/page keeps a stable GPU handle; CPU must not bind a different vertex buffer for each node. Page retirement waits for all referencing frame serials.
3. **GPU draw stream.** Add node/cluster IDs and GPU visibility state to the render representation. Use a single indirect command per output page (or a supported mesh-shader path), with shader-side node/cluster visibility. Do not rely on `maxDrawIndirectCount > 1`.
4. **GPU transition extraction.** Move Transvoxel transition tables and face sampling into compute/mesh stages. CPU meshoptimizer and CPU transition buffers leave the active GPU backend only after seam parity passes.
5. **GPU-resident source and LOD.** Move persistent source page lookup, edit-page updates, node hierarchy traversal and refinement decisions to GPU. CPU only uploads changed pages/commands and retains the gameplay/save authority.
6. **Remove duplicate CPU path from the active GPU backend.** Keep the indexed CPU renderer as a separate fallback, not as a hidden dependency of the GPU path.

## Acceptance gates

- No per-node GPU counter readback to allocate or emit geometry.
- No CPU loop over active terrain nodes to decide which GPU meshes are visible or to issue a draw per node.
- No CPU Transvoxel transition extraction, meshoptimizer or per-node render-payload construction in the GPU backend.
- GPU page allocator overflow is detected without out-of-range writes; previous coarse/complete coverage remains active on failure.
- Replacing a node deactivates its previous GPU generation before the replacement becomes active; no stale page geometry or duplicate surfaces.
- Unchanged geometry stays resident and is not uploaded again.
- Cave, tunnel, overhang, detached-solid, material/flag and all six transition-face seam cases pass parity checks.
- Vulkan validation and a fixed-camera runtime profile pass on the actual target device before the CPU fallback is removed.

## Current implementation status

This audit does not claim any renderer fix. The branch currently has the coupling points listed above. The source has been inspected, but this environment cannot run the repository's .NET build or Vulkan runtime validation. A large unbuilt rewrite would risk worsening the renderer's existing visual corruption; the implementation must be made in small transactions with local build and device validation between them.


## Follow-up implementation delta — 2026-12-24

The source has progressed past the initial audit's per-node readback and per-chunk regular draw findings:

- Regular output allocation and vertex emission now occur within one GPU page transaction. CPU receives only page-level used-vertex/overflow status after a frame fence.
- Regular GPU meshes share a page vertex buffer and one GPU-generated indirect command. A stable per-vertex page-member ID lets the vertex shader suppress inactive members.
- The main regular GPU draw path and regular GPU wireframe path submit per output page, not per regular mesh. The previous `DrawGpuRegularChunks` CPU loop has been removed.
- Shared output-page storage is fenced using last-use serials from both frames in flight.
- Main 3D SDF generation is GPU-eligible for transition nodes too. CPU still builds transition face sheets and transition-cell topology.

The remaining limitations in the original audit still apply to CPU LOD selection, source snapshot/edit-page preparation, transition geometry, CPU mesh optimization, construction of the active page/member mask, CPU page-level broad-phase culling and Vulkan command-buffer recording. This is a narrower hybrid renderer, not a fully GPU-owned renderer.

A fresh source audit at HEAD `c2b42a51dc3d31dc0416fa664346121d6f997bdb` confirmed:
- no `CountReadbackIndex` / `CompleteGpuCount` per-node count-return path;
- no `DrawGpuRegularChunks` method or per-regular-mesh `DrawIndirect` path;
- 32-byte CPU/GPU vertex layout and 8-word compute writer;
- GPU page finalizer, page indirect offset, active-member shader mask and page last-use fencing.

No .NET SDK, ShaderC CLI or Vulkan runtime is available in this session. Static source checks do not prove successful C# compilation, shader compilation, Vulkan synchronization or visual seam correctness.
