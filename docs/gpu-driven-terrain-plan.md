# GPU-driven terrain implementation plan

## Implementation update — 2026-12-24

Status: **source-integrated, not built or runtime-validated** on this revision.

### Moved into the GPU render path
- GPU procedural SDF now generates both the regular 3D sample lattice and compact, padded fine-resolution transition-face stencils. Face density, material/flags and the three-layer normal stencil are stored in one device-local source range.
- The regular-cell count pass now counts regular cells and active Transvoxel transition faces from GPU lookup tables.
- The geometry pass emits both regular and transition triangles into a persistent shared output page. Output allocation and indirect vertex-count finalization stay on the GPU; the old per-node count readback and CPU exact vertex-buffer allocation are not used.
- GPU mode skips CPU regular meshing, CPU transition meshing, CPU vertex/index packet construction and CPU meshoptimizer preparation. CPU-source packing remains only for configurations where procedural GPU SDF is disabled.
- GPU page visibility masks are read from indirect `firstInstance` when the Vulkan device exposes and enables `drawIndirectFirstInstance`. Each of the two frame slots owns a separate indirect command/mask; the current slot is updated only after its fence. Devices without that feature retain the push-constant fallback.
- GPU output pages are no longer CPU-frustum-rejected in the main terrain pass; clip-space transformation and Vulkan clipping decide which geometry reaches rasterization.

### Still CPU-owned — do not describe the renderer as fully GPU-driven
- The camera LOD selector, 2:1 balancing, root publication, packet/cache bookkeeping and missing/retry queues remain CPU-side.
- The world snapshot/source-page model remains CPU-authoritative. CPU requests only edited pages intersecting each node and uploads changed rows into a persistent shared GPU page table; the shader performs O(1) voxel-to-page lookup and reads the resident page payload on GPU.
- CPU retains output-page activation/retirement policy and builds the small active-page list. It records one indirect draw per active output page; the device reports `maxDrawIndirectCount=1`, so there is no multi-draw batching across pages.
- A page-level two-word status readback (`usedVertices`, `overflow`) still gates replacement activation so an invalid/overflowed page cannot hide the last complete LOD. Per-node geometry counts are no longer read back.
- Brush intent/edit transactions, save/load, streaming, camera/environment constants and Vulkan command-buffer submission remain CPU control-plane responsibilities.

### Validation boundary
- Transvoxel table offsets, transition case weights, face compaction, fine face padding, output word counts and frame-slot indirect offsets have been statically cross-checked against the current source.
- The changes have **not** been compiled with .NET/ShaderC and have **not** been exercised on the target Vulkan device in this environment. Treat seam correctness, shader compilation, Vulkan synchronization and visual output as unverified until the local build plus validation-layer/runtime checks pass.
- Preserve the prior complete/coarse generation on output-page failure. Do not remove the CPU indexed fallback globally until the GPU path passes parity and seam tests.

---


Status: phased implementation in progress  
Target branch: `feature/gpu-driven-terrain`  
Base: `main` at merge commit `fb31d1368cf211d3f214471cbf504906eb2a6e43`  
Scope: move the expensive terrain preparation, visibility selection and draw submission to the GPU while minimizing CPU↔GPU synchronization and transfers. Preserve the CPU world model and a working non-mesh-shader fallback.

## Current execution status — 2026-12-20

Implemented in the latest pass:
- Restored the production LOD throughput profile through settings schema 22. Schema-21 diagnostic throttles (one worker, eight nodes/frame and 1 ms capture budget) no longer persist into normal runs; migration restores 2–6 workers, 32 nodes/frame and 2.5 ms capture budget.
- Reduced false empty-region classification risk: LOD source classification samples interleaved X/Z positions for 32–128 m nodes, records whether a uniform result is an analytical proof or a sample-based shortcut, and revalidates sample-based empty nodes before they become visibly large.
- Added a synthetic narrow-valley regression case that is invisible to the previous 3×3×3 interior probe lattice.
- Vulkan physical-device selection now prefers discrete/integrated hardware and then devices advertising the mesh-shader feature / indirect-count extension. Extension support is only detected and scored; no unsupported extension is enabled as an active render path.

Latest run:
- Source archive: `Huh-HAH-heh/logs/20261220-163949-462-6260.zip`.
- 233.6 s / 20,893 frames / 89.8 average FPS.
- Worker count was 1, queue median/max 96, in-flight median/max 97 and missing-packet median 47,439. The run was strongly CPU-side: SDF sampling total median ~880 ms/s; VMA uploads were comparatively short.

Added in the Phase 0/1 source pass (runtime validation pending):
- Two frames-in-flight are source-integrated; local build and Vulkan validation are still required before acceptance.

Added in the first Phase 4A compute pass (runtime validation pending):
- `RIMCLONE_GPU_TERRAIN_CLASSIFY=1` enables an opt-in regular-cell classification dispatch on the graphics/present queue, which must also support compute.
- The worker transfers the existing pooled SDF sample array without copying it. A bounded queue and two frame-slot workspaces prevent unbounded memory growth and reuse before the corresponding fence.
- The shader computes the same eight-corner case code and active-cell count as the regular CPU Transvoxel path. After the frame fence, a diagnostic readback compares every case code and count against the CPU oracle.
- This is a correctness probe, not yet GPU meshing. CPU vertices, normals, indices, materials, flags, transition cells and draw submission remain authoritative. Do not expect a performance gain from enabling this validation mode.
- Two frame slots, each with its own primary command buffer, fence, image-acquired semaphore and depth attachment/framebuffer set.
- Present-completion semaphores remain indexed by swapchain image, so they are not reused merely because a frame-slot fence signaled.
- Mesh buffers are retired against the last-use serial recorded independently for each frame slot; a buffer is destroyed only after both relevant slot fences have completed.
- Per-slot Vulkan timestamp query pools measure frame, sky, main terrain, overlay and GUI GPU intervals.
- Timestamp results are consumed only after the matching slot fence signals, without the query WAIT flag or a separate readback stall. Results are aggregated into one diagnostic line per 120 samples.
- Physical-device diagnostics now include graphics-queue timestamp support, valid timestamp bits and timestamp period.

Not implemented in the 2026-12-20 status snapshot below (updated implementation notes follow):
- GPU indirect culling/submission and GPU-resident meshlet payload.
- GPU Transvoxel transition-cell meshing, GPU LOD and GPU indirect visibility/culling.
- Mesh Shader path.
- GPU execution of brush falloff/smoothing and persistent GPU-resident sparse edit pages.

## Renderer material-submission reduction — 2026-12-21

Implemented on `feature/gpu-driven-terrain`:
- `TerrainGpuVertex` now carries packed `MaterialId | Flags << 16`.
- The upload adapter duplicates a shared vertex only when it is referenced by triangles with different material/flag pairs. Meshoptimizer still runs before this expansion, and meshlet bounds are built from the final remapped topology.
- The terrain fragment shader selects the material tint from the per-vertex flat attribute.
- `DrawTerrainChunk` now submits one indexed draw for the complete chunk instead of one draw per material range. The CPU no longer changes material push constants between ranges.

Trade-off:
- Vertex storage can grow where material boundaries previously shared vertices. This is intentional and bounded by the number of material/flag groups touching a source vertex; compare `gpu_vertex_bytes` and `gpu_index_bytes` in the next profile.
- This reduces CPU command recording and moves material selection into the GPU shader, but it is not GPU meshing. SDF sampling, Transvoxel regular/transition extraction, meshoptimizer and upload preparation are still CPU-side.
- The CPU indexed path remains the actual geometry producer. Do not describe this commit as completion of the GPU terrain backend.

Validation state:
- Source and shader wiring were checked on the branch. A local .NET build and Vulkan runtime/validation-layer run were not performed in this session.

The CPU indexed path remains the fallback. These Phase 0/1 changes are source-integrated but have not yet been built or run on a Vulkan device; treat the phases as pending acceptance until the local build, validation-layer run and fixed-camera profile pass.

Implemented on this branch before beginning the GPU backend:
- Correct-run performance analysis: `docs/performance-analysis-2026-12-20.md`.
- Once-per-second resource sampling plus fixed atomic per-stage timing counters; CSV distinguishes missing mesh packets from capture backlogs.
- Timings for SDF sampling, Transvoxel extraction, worker queue/build, mesh optimization, brush/preview, VMA upload, command recording, pure frame-fence wait and post-fence drains.
- Geometry preview no longer displaces vertices independently per patch; Paint remains previewable.
- Changed-SDF root patches plus an LOD-scaled halo are grouped for atomic publication and remain grouped until the accepted source revision is fully published.

Phase 0/1 now has a source implementation as described above, but is not accepted until built and profiled on the target Vulkan device. GPU indirect submission, GPU meshlet payload/culling, GPU meshing, GPU LOD and Mesh Shader execution remain unimplemented. Keep the CPU indexed path as fallback.

## Fresh LOD publication correction — 2026-12-20

- Root-wise publication now includes the union of new selector roots and roots represented by the old active draw list. Roots that disappear from the new selector because they are surface-free receive empty target buckets; those buckets participate in the same transition/edit publication group and retire old geometry instead of leaving it active indefinitely.
- Diagnostic event: `LOD_RETIRED_ONLY_ROOTS`.
- Completed packet publication limit was raised from 8 to 24 per frame. This is a throughput cap, not a quality reduction. Validate frame-time spikes and heap growth in the next run before raising it further.
- The two-color triangle wireframe is intentionally two passes: red hidden edges with depth testing disabled and cyan visible edges with depth testing enabled. The overlay expands each triangle to three line segments and runs both passes, so performance comparisons must record whether wireframe is enabled.

## Persistent LOD bake cache — source implementation added

- Completed Transvoxel node packets and their prepared GPU vertex/index/range/meshlet arrays are stored under the local application cache directory.
- The existing coarse-bootstrap and camera-refinement flow is retained. A matching disk record bypasses per-node source snapshot capture, CPU Transvoxel meshing and meshoptimizer; fresh Vulkan buffers are still uploaded for the current device session.
- Empty-node tombstones are cached as well, avoiding repeated scans of air-only nodes.
- Cache identities include procedural-world configuration, node coordinates/LOD, transition mask and content hashes of edited source pages intersecting the node and its mesher halo. Source edits therefore invalidate only affected node records.
- Writes are queued to a bounded background writer, flushed to temporary files and atomically renamed. Cache size is pruned when it exceeds its configured budget.
- A cold visit still generates and saves missing nodes once; later visits reuse saved coarse coverage immediately as each node is loaded and restore detail progressively as requested by the camera.
- Implementation is source-integrated on `feature/gpu-driven-terrain`; local .NET build, cache-corruption tests, cold/warm disk profile and Vulkan runtime validation remain pending.

Details: [Persistent terrain LOD bake cache](terrain-lod-bake.md).

## 1. Goal and constraints

The goal is not to maximize GPU utilization as a percentage. The goal is to minimize idle time caused by CPU/GPU dependencies and make the GPU execute a long sequence of useful terrain work without CPU readbacks between stages.

Target flow:

1. CPU owns authoritative gameplay state, edits, persistence, streaming and camera/gameplay input.
2. CPU sends only changed source pages, small edit commands and per-frame camera/constants.
3. GPU keeps a persistent render-side source representation and geometry cache.
4. GPU evaluates density, selects/refines visible terrain, builds or updates geometry, generates meshlets, culls clusters and builds draw commands.
5. Graphics consumes GPU-produced data directly.
6. CPU reads back only explicit, infrequent diagnostics/picking results. No per-frame geometry, visibility or meshlet readback.

Constraints:
- Keep `TerrainWorldData` as the authoritative source of truth for game state and save/load.
- Do not replace the 1 m source spacing or current terrain semantics as part of the renderer migration.
- Preserve tunnels, caves, overhangs, detached geometry, material identity, flags and edit behavior.
- Preserve current coarse coverage/fallback while finer geometry is being prepared.
- Do not upload or rebuild unchanged geometry.
- No `Thread.Sleep`, `Task.Delay`, heavy locks or blocking worker synchronization.
- Keep CPU indexed rendering as a fallback until a GPU path is validated.
- Do not require `VK_EXT_mesh_shader`; it is an optional fast path.
- Do not claim a phase is complete until it is built and tested on a real Vulkan device.

## 2. Current main baseline (verified from source)

### Source data
- `TerrainWorldData` is the CPU authority.
- Edited source blocks are 16³ samples and use signed `short` density plus `ushort` material and flags arrays.
- Edited density is decoded using `TerrainGrid.DensityQuantization`.
- Base density is generated by `TerrainDensitySource`, `TerrainLandform`, `TerrainNoise` and `TerrainCaveField`.
- `TerrainBaseDensityPageCache` caches immutable 16³ base pages on CPU (default capacity 512).
- Edit blocks use copy-on-write forks and revisions.

### Meshing and workers
- The active camera LOD worker uses `TerrainLodTransvoxelMesher` on CPU.
- The worker then calls `TerrainGpuMeshAdapter.Build`, which runs the meshoptimizer CPU pipeline.
- `BuildMeshletsFlex`, `OptimizeMeshlet` and `ComputeMeshletBounds` currently run on CPU.
- Resident chunks retain compact meshlet bounds, but meshlet-local vertex/triangle scratch payload is pooled and discarded.
- The adaptive source hierarchy/mesher exists separately; it is not the active camera worker mesher. Do not silently switch it on during this migration.

### Vulkan renderer
- Persistent VMA vertex/index buffers and geometry hash suppression already exist.
- Current draw path calls `DrawIndexed` for indexed ranges; it does not consume meshlet payload.
- The renderer now waits on the selected frame-slot fence in a two-slot ring; each slot owns its command buffer, acquire semaphore and depth resources. Runtime acceptance remains pending.
- Terrain uploads and preview publication are batched/limited; preserve the existing no-reupload behavior.
- BRUTAL bindings already expose compute pipeline/dispatch and mesh/task shader API types, but the application does not yet enable or use a mesh-shader pipeline.

### Known limitations to preserve as explicit limitations
- Meshlet metadata is currently bounds-only; it is not GPU cluster rendering.
- Meshlets do not reduce triangle count by themselves.
- Occlusion culling does not exist in the current renderer.
- The adaptive camera LOD route is not production-ready.
- A full build/test run is required on the developer machine; this planning step does not assert compilation or runtime correctness.

## 3. Target architecture

### 3.1 CPU responsibilities

Keep on CPU:
- authoritative `TerrainWorldData`, edit transactions and revisions;
- world persistence and streaming from storage;
- gameplay, physics and simulation;
- brush intent and edit commands;
- resource residency policy and high-level budgets;
- fallback renderer and device capability selection;
- low-frequency diagnostics consumption.

CPU should not:
- sample every terrain point for every camera LOD rebuild;
- build final terrain vertices/indices for the GPU backend;
- run meshoptimizer for the GPU backend;
- enumerate every visible cluster and issue one draw call per cluster;
- wait synchronously for geometry, visibility or counters from the GPU.

### 3.2 GPU responsibilities

Move to GPU in stages:
- procedural base SDF evaluation;
- sparse edited-page lookup and density/material/flag override application;
- node/LOD visibility and refinement decisions;
- SDF cell classification;
- prefix-sum output allocation;
- vertex/normal/material/triangle generation;
- meshlet construction and bounds;
- frustum, cone/backface and later Hi-Z occlusion culling;
- visible-list and indirect-command generation;
- debug geometry and per-pass timing/counters.

### 3.3 Persistent GPU memory model

Use long-lived device-local arenas, not one allocation per node or per frame.

Logical resources:
- `TerrainSourcePageTable`: coordinate → resident source page slot, revision and flags.
- `TerrainEditedDensityPages`: 16³ signed-short density overrides.
- `TerrainEditedMaterialPages`: 16³ ushort material overrides where present.
- `TerrainEditedFlagPages`: 16³ ushort flag overrides where present.
- `TerrainNodeBuffer`: node bounds, parent/child references, source revision, LOD and residency state.
- `TerrainGeometryArena`: persistent vertex/index or meshlet payload ranges.
- `TerrainMeshletDescriptorBuffer`: vertex/triangle ranges, material/flags, bounds and generation.
- `TerrainVisibilityBuffer`: visible cluster/node IDs and rejection counters.
- `TerrainIndirectCommandBuffer` + count buffer: generated GPU draw commands.
- `TerrainDebugBuffer`: optional debug line/point records generated on GPU.

All arena allocations are versioned. Replaced ranges are retired only after the timeline/fence value of their last GPU use has completed. Capacity overflow must be detected in shaders and reported via a small asynchronous counter; never write past a buffer.

### 3.4 CPU↔GPU communication contract

Upload only:
- changed 16³ edit pages or page-table updates;
- newly streamed source data where required;
- brush/edit command parameters when edits are evaluated on GPU;
- camera/frustum matrices and small per-frame constants;
- rare node/streaming metadata changes.

Avoid:
- CPU readback of visible meshlet lists;
- per-frame readback of geometry counts;
- per-frame readback of SDF samples;
- copying full terrain snapshots when only a few pages changed;
- synchronous query waits.

Use a staging upload ring and batched copies to device-local buffers. If a dedicated transfer queue exists and benchmark results justify it, use it with timeline semaphore handoff; do not assume a second queue guarantees overlap.

## Priority adjustment from the latest profile — 2026-12-20

The implementation order is measurement-driven, not strictly numeric. The latest run recorded approximately 880 ms/s of summed SDF sampling and 1,001 ms/s of summed worker build time, while terrain command recording was approximately 48 ms/s. Therefore:

1. Phase 1 now has a two-slot source implementation; first validate fences, per-slot depth/framebuffers, per-image present semaphores and deferred buffer retirement under Vulkan validation.
2. Validate Phase 0 timestamp queries and capture a fresh fixed-camera baseline with actual GPU frame/sky/terrain/overlay/GUI timings.
3. Pull the Phase 4A/4B GPU source sampling and meshing work ahead of Phase 2/3 draw submission. Start with a bounded 16³ edited/base page and one deterministic fixture, then add the complete Transvoxel cell/transition path and procedural field parity.
4. Keep Phase 2/3 GPU culling and indirect draw work as a later CPU submission optimization unless fresh profiling shows command recording becoming dominant.
5. Preserve the CPU mesher and indexed renderer until GPU output matches topology, materials, edit revisions and seam tests on real devices.

The goal is to offload the measured CPU-heavy SDF/build stages, not merely to increase GPU utilization or reduce a comparatively small draw-recording stage.

## 4. Implementation phases

Each phase must leave the project runnable and preserve a fallback.

### Phase 0 — Baseline and measurement contract

Before moving work:
- Capture a repeatable camera path and terrain workload on the current main baseline.
- Record CPU frame time, CPU meshing time, CPU meshoptimizer time, upload bytes/time, draw-call count, fence wait, GPU frame time, GPU pass timings, VRAM and RAM.
- Add timestamp-query instrumentation for existing GPU passes and asynchronous result consumption.
- Record device capabilities: Vulkan API, queue families, storage-buffer limits, indirect draw count support, mesh/task shader extension/features and timestamp support.
- Keep CPU reference output and existing terrain boundary tests as the correctness oracle.

Deliverable: a baseline report with hardware/driver/configuration and a reproducible scenario. No optimization is accepted solely from average FPS.

### Phase 1 — Remove unnecessary frame serialization

Replace the single global frame resource/fence usage with a small frames-in-flight ring (currently implemented as 2 slots):
- one primary command buffer, fence, image-acquired semaphore, depth image and per-swapchain-image framebuffer set per frame slot;
- keep render-finished semaphores indexed by swapchain image, because frame-slot fence completion alone does not prove that presentation has consumed a semaphore;
- wait only when reusing the selected frame slot, not once per frame on a single global fence;
- track the last-use serial of each terrain chunk independently for both frame slots; retire its buffers only after both corresponding slot fences have completed;
- avoid resetting/reusing command buffers, depth attachments or mapped upload ranges while their frame slot may still consume them;
- preserve low-latency camera input and do not allow unbounded CPU frame queuing.

Acceptance:
- no global one-frame fence serialization;
- each frame slot's command buffer, depth attachment, acquire semaphore and fence are reused only after that slot completes;
- present-wait semaphores are not reused before the acquired swapchain image becomes available again;
- retired chunk buffers remain alive until both slot-specific last-use serials complete;
- GPU timestamps are read only after the corresponding frame fence and never with a query WAIT flag;
- CPU and GPU overlap is visible in timestamps/profiling;
- no new GPU-wide idle wait inserted into the render loop.

### Phase 2 — GPU-driven submission with existing CPU meshes

Do not rewrite Transvoxel yet. First prove that command submission can become GPU-driven:
1. Add stable GPU draw descriptors for existing resident chunks/material ranges.
2. Upload camera/frustum constants.
3. Dispatch a compute culling pass over chunk/range descriptors.
4. Write `VkDrawIndexedIndirectCommand` records and a draw count in GPU buffers.
5. Submit via `vkCmdDrawIndexedIndirectCount` when supported; otherwise use a bounded fixed-count indirect buffer with zeroed inactive commands or the existing indexed fallback.
6. Keep the current direct indexed renderer behind a runtime fallback/debug switch.

Start with chunk/range culling, not per-meshlet culling: current resident meshlets do not retain a draw-ready payload. This phase avoids coupling first validation to meshlet topology.

Acceptance:
- CPU no longer loops over every visible terrain draw range in the GPU-driven mode;
- zero per-frame visibility readback;
- direct fallback and indirect path produce the same visible terrain;
- draw count overflow and descriptor invalidation are handled safely.

### Phase 3 — GPU-resident meshlets and cluster culling

The current CPU builder keeps bounds only. Introduce a real GPU consumer:
- Define a compact meshlet descriptor and payload format with explicit material/flags identity.
- Build meshlet payload either from the uploaded optimized indexed mesh using a GPU compute builder, or keep CPU meshoptimizer as a temporary upload-time builder and retain its packed local vertex/triangle payload. Benchmark memory and CPU cost before choosing the permanent route.
- Keep cluster boundaries within each `MaterialId + Flags` draw range.
- Place descriptors and payload into persistent arenas.
- Compute sphere/cone bounds; validate sphere containment and conservative cone behavior.
- Dispatch compute culling to write visible meshlet IDs and indirect commands.
- Add debug visualization of meshlet colors, bounds, cone axes/cutoffs and rejection reason.

Do not create one CPU draw call per meshlet. The GPU must generate the visible list and indirect commands.

Acceptance:
- every source triangle is represented exactly once across meshlets;
- meshlet limits and material/flags boundaries are preserved;
- culling has no false negatives (conservative false positives are acceptable);
- fallback indexed rendering remains available;
- debug view can select a meshlet and display its metadata.

### Phase 4 — GPU SDF meshing (first data-driven, then procedural)

Split into two substeps to reduce risk.

#### 4A. GPU mesher against uploaded source samples
- Upload a bounded immutable source sample volume/page set for a test node.
- Implement compute classification, prefix sum and geometry generation.
- Port the active regular Transvoxel cell tables and transition-cell logic without changing topology rules.
- Write vertices, normals, material IDs, flags and indices into the geometry arena.
- Use a GPU-generated count/indirect draw path; do not read back the generated mesh.
- Compare against the CPU `TerrainLodTransvoxelMesher` oracle using deterministic sample fixtures, triangle/edge coverage, winding, materials, bounds and crack tests.

This is a temporary validation path; it may upload more samples than the desired final design.

#### 4B. GPU procedural source evaluation and sparse overrides
- Port `TerrainDensitySource`, `TerrainLandform`, `TerrainNoise` and `TerrainCaveField` into shared/versioned GLSL source or shader modules.
- Reproduce the same integer hash/seed behavior, world coordinates, boundary handling and material rules.
- Keep edited 16³ blocks as sparse signed-short/ushort page overrides, indexed through the GPU page table.
- GPU evaluates base procedural density only when no edited density override exists.
- Upload only changed pages/page-table entries after a brush commit.
- Keep CPU source as authority and golden test implementation.
- If exact direct procedural evaluation is slower than maintaining a GPU base-density cache, benchmark both; choose the faster path while retaining sparse page updates.

Acceptance:
- deterministic CPU/GPU field parity within a documented density tolerance, including points near zero;
- no lost or resurrected edits after page upload/eviction;
- all cave/tunnel/overhang regression fixtures pass;
- no seams at node and LOD boundaries;
- unchanged source pages and geometry are not re-uploaded/rebuilt.

### Phase 5 — GPU LOD selection and refinement

Only after source evaluation and GPU meshing are reliable:
- Upload persistent node hierarchy and per-node summaries/revisions.
- Run GPU traversal against camera/frustum and screen-space error.
- Apply existing LOD limits and conservative feature-preservation rules for edited pages and authored cave/cliff regions.
- Enforce 2:1 neighbor balance and produce Transvoxel transition masks.
- Preserve coarse bootstrap/fallback until children are ready.
- Limit per-frame refinement work by GPU budget; schedule nearest/highest-error nodes first.
- Keep streaming decisions on CPU: if GPU selects a node whose source page is not resident, emit a compact missing-page request through a bounded asynchronous readback path. Do not read back the full traversal tree.

Acceptance:
- no holes, overlaps or T-junction cracks during camera movement and edit updates;
- stable LOD hysteresis and bounded refinement;
- no GPU dispatch can overflow output queues silently;
- missing-page requests do not stall rendering.

### Phase 6 — Mesh Shader fast path

Optional backend, not a prerequisite:
- Query `VK_EXT_mesh_shader` support and `VkPhysicalDeviceMeshShaderFeaturesEXT` before device creation.
- Enable extension and task/mesh shader feature bits only when supported.
- Implement Task Shader coarse cluster selection and Mesh Shader primitive emission from the resident meshlet payload.
- Keep Compute + Indirect + indexed rendering as the portable fallback.
- Compare both paths per GPU and select using capability/configuration, not assumptions.

Acceptance:
- visual parity with the indirect indexed path;
- no extension required for startup;
- benchmark proves a benefit on target devices before making it default.

### Phase 7 — Terrain Visual Debugger

The debugger shares exactly the same source, hierarchy, geometry and meshlet buffers as the normal renderer.

GPU-rendered layers:
- source sample grid, signed density and zero isosurface;
- source pages and edited-page overlay;
- hierarchy nodes, LOD colors and transition faces;
- triangle wireframe, vertex normals, material IDs and flags;
- meshlet colors, bounds spheres/AABBs, cone axes/cutoffs;
- frustum/cone/occlusion rejection and visible clusters;
- GPU-generated draw/dispatch diagnostics.

Interaction:
- integer ID render target for node/meshlet/triangle selection;
- click/hover selects IDs without rebuilding terrain;
- small metadata readback only for the selected object, asynchronously;
- global/region/detail inspection scales;
- debug layers can be enabled independently and must not allocate a separate full terrain mesh.

Instrumentation:
- GPU timestamp query per pass;
- per-pass counters for tested/visible/rejected clusters and generated vertices/triangles;
- memory arena occupancy/high-water marks;
- upload bytes and changed-page count;
- query results consumed several frames later, never with a blocking wait.

This phase should begin in Phase 0 with IDs/counters and evolve with the GPU structures; it must not be postponed until after the GPU rewrite.

## 5. Data and synchronization invariants

1. Every GPU buffer range has owner, capacity, generation and last-use timeline value.
2. A stale worker/GPU result cannot publish over a newer source revision.
3. A page update invalidates only nodes whose sampling bounds plus mesher halo intersect that page.
4. Parent/coarse fallback remains renderable until child geometry and transitions are ready.
5. Geometry hash/revision suppresses unchanged uploads.
6. All GPU producer→consumer transitions use explicit Vulkan memory dependencies/barriers.
7. Cross-queue ownership transfer is explicit when distinct queue families are used.
8. No host read is needed between compute stages.
9. GPU output allocation uses bounded buffers + prefix sums; overflow is reported and retried/split safely.
10. Diagnostics are observational: enabling a layer must not change terrain topology or LOD selection.

## 6. Testing strategy

### CPU reference tests
- Preserve current Transvoxel test fixtures.
- Add deterministic source density fixtures for flat plane, cliff, cave, tunnel, overhang and disconnected solid.
- Test block edges, world boundaries, page overrides and edit revisions.
- Test transition masks and mixed LOD neighbor configurations.

### GPU parity tests
- Read back only test-sized output after explicit completion in an offline test, not during runtime rendering.
- Compare field values, material/flags, output bounds, winding and surface coverage.
- Validate no missing/duplicate triangles and no out-of-bounds writes.
- Run with validation layers and synchronization validation where available.

### Runtime acceptance
- Same fixed camera path and edit workload before/after each phase.
- Compare CPU time, GPU time, fence/timeline waits, bytes uploaded/read back, draw/dispatch counts, geometry rebuild counts, VRAM/RAM.
- Test both mesh-shader-capable and fallback devices.
- A speedup is not accepted if cracks, stale geometry, material errors or edit regressions appear.

## 7. Risks and decisions

- **Procedural parity:** GLSL floating-point behavior can differ from .NET math. Keep CPU reference and test near the zero isosurface; avoid changing terrain semantics while porting.
- **GPU meshing capacity:** geometry output is variable-sized. Prefix sum, strict capacity checks and overflow reporting are mandatory.
- **Memory pressure:** keeping CPU packets, source pages, GPU geometry and fallback geometry can duplicate data. Measure residency and evict only after last GPU use; preserve the coarse fallback policy.
- **Meshlet memory:** retaining local payload duplicates some topology unless the GPU builder creates a shared indexed/cluster representation. Benchmark both.
- **GPU LOD complexity:** adaptive neighbor balance and Transvoxel transitions are correctness-sensitive. Do not migrate LOD selection before meshing and culling are validated.
- **Mesh shader availability:** optional path with capability query and fallback.
- **GPU over-subscription:** meshing/culling can compete with rasterization. Use measured per-frame compute budgets and prioritize visible/high-error work.
- **Readback latency:** diagnostics/stream requests are asynchronous and revision-tagged; never block the frame loop.

## 8. First implementation tasks

Phase 0/1 source work and the first Phase 4A.0 source-sample classifier are implemented on `feature/gpu-driven-terrain`. Both remain pending local build and Vulkan runtime acceptance. Continue with 4A incrementally: GPU prefix-sum allocation, regular-cell geometry, Transvoxel transition cells, then CPU-oracle parity. Preserve the CPU indexed renderer and the existing GeometryHash cache until the complete GPU output is proven equivalent. Procedural source evaluation and GPU LOD traversal come later; do not make those additional failure sources part of the first meshing pass.

## Phase 4A.0 acceptance and next steps

The GPU classifier is deliberately isolated from visible geometry and disabled by default. Acceptance requires a local .NET build, Vulkan validation layers, and repeated `GPU_SDF_CLASSIFY OK` records across edited and streamed nodes. A mismatch or validation warning blocks advancement.

Next steps, in order:
1. GPU prefix-sum allocation with explicit capacity/overflow counters.
2. GPU regular-cell vertex, normal, material/flags and index generation into persistent device-local arenas.
3. GPU Transvoxel transition-cell generation and CPU-oracle parity at all LOD boundaries.
4. Switch indexed draw to GPU-generated output only after full parity; preserve CPU fallback and unchanged-geometry cache.
5. Move procedural SDF evaluation and sparse edited-page lookup to GPU only after uploaded-sample meshing is correct.


## Phase 4A.1 — GPU regular Transvoxel geometry (source-integrated, opt-in)

Added on `feature/gpu-driven-terrain`:
- `RIMCLONE_GPU_TERRAIN_MESH=1` creates a compute pipeline from the existing Brutal ShaderC path and uploads the existing Transvoxel regular-cell lookup tables once into persistent storage-buffer ranges.
- A compute invocation handles one regular cell: it reads the immutable signed-density lattice, resolves the Transvoxel case/edge interpolation, computes central-difference normals, applies the same secondary transition shift, and writes packed position/normal/material/flag vertices directly into a device-local arena range.
- The compute pass writes a Vulkan `VkDrawIndirectCommand`; the renderer draws the output with `DrawIndirect`. There is no geometry readback.
- The renderer can now publish a GPU-only regular mesh when the CPU transition packet is empty. When transition faces exist, the CPU transition mesh and GPU regular mesh are drawn together.
- GPU mode bypasses the existing CPU mesh bake because its format stores CPU meshes rather than the GPU source sample block; CPU mode retains the existing bake behavior.
- Input sample and material/flag storage ranges are released only after the frame-slot fence that consumed the compute dispatch. Generated vertex and indirect ranges stay resident with the owning terrain chunk and retire against the last-use frame serials.
- Frustum bounds union the full node bounds with any CPU transition-face bounds. GPU-only nodes are excluded from the CPU wireframe path rather than passing empty CPU index arrays into it.
- Geometry hashes include the source density and material/flag payload, so unchanged physical source data still follows the existing no-rebuild/no-reupload path.
- Shared edge endpoints are evaluated in a canonical sample-index order to avoid adjacent cells interpolating the same edge in opposite floating-point order.
- The output is currently triangle soup (three vertices per triangle), allocated to the exact CPU-counted triangle total. This avoids a readback but duplicates shared vertices; a GPU prefix-sum/indexed output path is still needed for lower VRAM use.
- This phase uses Vulkan Compute + `DrawIndirect`; it does not enable or use `VK_EXT_mesh_shader`.

Still CPU-side in this phase:
- `TerrainLodChunkSamples.Capture` evaluates the base density source and applies the CPU snapshot's sparse edited 16³ pages.
- Active-cell classification, exact triangle-count/output-capacity calculation and per-sample material/flag packing still run on CPU.
- Transvoxel transition faces remain CPU-generated. The GPU path emits only regular cells and must not be treated as a complete adaptive-LOD mesher.
- CPU packet construction, worker scheduling and source revision publication remain on CPU. CPU meshoptimizer is bypassed for GPU-generated regular cells; it still processes any CPU transition packet.

Validation:
- This change is source-integrated but not accepted yet. No local .NET build, shader compilation on the target machine, Vulkan validation-layer run, visual comparison or performance profile was available in this session.
- The path is opt-in and the default CPU indexed renderer remains unchanged. Enable only for a local test run with `RIMCLONE_GPU_TERRAIN_MESH=1`.
- Until parity tests pass, do not merge this into `main` or make it the default.

Next required work:
1. Add CPU-oracle parity fixtures for the 256 regular cases, material boundaries, exact-zero samples, and transition-shift boundaries.
2. Move procedural density evaluation to GPU while preserving clip bounds and sparse edited-page overrides; compare against `TerrainDensitySource` at all sample points near the zero isosurface.
3. Move transition-cell meshing to GPU and prove seam parity across all six faces and 2:1 LOD neighbors.
4. Replace CPU active-cell sizing with bounded GPU prefix-sum allocation before claiming source capture is GPU-driven.

## GPU terrain execution added — 2026-12-21

### Regular-cell geometry and submission

- The opt-in `RIMCLONE_GPU_TERRAIN_MESH=1` path dispatches regular Transvoxel cell extraction on compute and writes unindexed triangle vertices plus an indirect draw command to persistent GPU arena ranges.
- CPU still captures the signed SDF lattice, resolves material/flag metadata, counts active cells and computes an exact output-capacity bound. Transition face sheets and their transition triangles remain CPU-generated. The regular GPU path now applies the same secondary vertex shift as the CPU Transvoxel regular-cell path at transition boundaries.
- The CPU indexed mesh remains the fallback and still provides transition-face geometry. GPU and CPU packets are not yet a full replacement of one another for every LOD/mask combination.

### GPU frustum culling and indirect draws

- When the physical device reports and enables `multiDrawIndirect` with `maxDrawIndirectCount > 1`, active CPU-indexed chunks are grouped by shared vertex arena segment, index arena segment and index format.
- A compute pass evaluates the six existing conservative frustum planes against one AABB per chunk and writes `VkDrawIndexedIndirectCommand` records. Invisible chunks receive `indexCount = 0`; no per-frame visibility readback is used.
- Each group binds one vertex buffer and one index buffer and issues one multi-draw indirect call for its chunk range. Devices without the required feature retain the per-chunk CPU draw fallback.
- Group metadata and indirect buffers are persistent arena allocations. Groups are rebuilt only when the active draw list or a resident mesh changes; replaced groups are retired after both frame-slot serials and staging transfer completion.

### Additional material lookup offload — 2026-12-21

- For snapshots whose captured source region contains no edited storage blocks, the CPU no longer performs a per-solid-sample material/flag lookup during GPU meshing capture. The packed metadata words are explicitly cleared, and the regular-cell compute shader reproduces the procedural material bands from sample coordinates and world dimensions.
- Nodes whose capture contains any stored block retain the CPU material/flag path, so paint/material edits and flags are not lost. This is deliberately conservative: a stored block anywhere in the captured region keeps that node on the CPU metadata path.
- World width/depth are passed in the compute push constants and included in the geometry hash.
- This moves only procedural material classification; it does not yet move the base SDF sample loop or CPU output-capacity count.

### Remaining CPU work (explicit)

- Sparse edited-page lookup and SDF evaluation for edited/clipped nodes or nodes with active Transvoxel transition masks.
- Transition face-sheet sampling and transition-cell generation.
- LOD selection, snapshot capture, packet/cache/bake lifecycle and gameplay/world authority.
- CPU indexed meshing remains the compatibility/fallback route when GPU regular meshing is not enabled.


- The frame timestamp window now reports a separate `compute` interval around GPU regular meshing, the optional classifier and GPU draw culling. This avoids hiding compute time outside the graphics render-pass terrain timestamp. Results are consumed only after the matching frame fence.
- GPU draw culling is only instantiated when the selected graphics/present queue also advertises compute support. Pipeline initialization failure or missing `multiDrawIndirect` falls back to the CPU indexed draw path.

### Acceptance required

The source path is integrated but not runtime-accepted. Run a Release build, the terrain test project, Vulkan validation layers and a fixed-camera profile on the target device. Compare GPU regular geometry against CPU output across edited/unedited patches and every transition-mask orientation. Check `GPU_DRAW_GROUPS`, `gpuFrameMs`, `gpuTerrainMs`, `frame_fence_wait_ms`, arena segment/free/retired counts and missing LOD coverage. A shader overflow or any seam/material mismatch blocks enabling the corresponding GPU path by default.


## GPU procedural SDF compute pass — 2026-12-21

Source-integrated as an opt-in stage:
- `RIMCLONE_GPU_TERRAIN_MESH=1` enables regular GPU Transvoxel meshing.
- `RIMCLONE_GPU_TERRAIN_SDF=1` additionally enables the procedural SDF compute pass. The SDF flag is ignored unless the GPU mesher is enabled.
- Optional `RIMCLONE_GPU_TERRAIN_SDF_VALIDATE=1` keeps a CPU reference capture for eligible unclipped, transition-free nodes (including edited nodes) and compares active-cell/triangle totals after GPU readback. A mismatch is rejected and the previous LOD stays visible. This mode intentionally restores CPU SDF sampling overhead and is for parity diagnostics only.
- The compute shader ports the deterministic Perlin/fractal noise, landform composition (mountain belt, volcanic caldera, mesa, rimmed basin and central massif), cave capsules/ellipsoids, cliff field, surface perturbation and world-boundary sign convention.
- It writes density and material/flag words in the existing packed source buffer. Clean nodes leave metadata zero for procedural material resolution; edited nodes apply sparse material/flag overrides before regular-cell meshing.
- The renderer inserts a compute-write → compute-read memory barrier between the SDF, count and regular-cell meshing dispatches.
- A second GPU compute pass classifies the post-SDF samples with the same regular Transvoxel lookup table and atomically writes active-cell and triangle totals.
- Only two 32-bit counters per processed node are read back, and only after the matching frame fence. The VMA readback is per-frame-slot, non-blocking from the render loop, and uses device-reported `minStorageBufferOffsetAlignment` for descriptor offsets. Logs report `GPU_PROCEDURAL_SDF_COUNTS OK/MISMATCH`.
- The GPU SDF pass is restricted to unclipped snapshots with no active Transvoxel transition mask. Edited pages are supported through sparse per-sample overrides; clipped and transition-mask nodes retain CPU SDF sampling to preserve existing source and seam behavior.
- The new shader pipelines and readback buffers are initialized only when the SDF flag is enabled. The runtime capture flag is enabled only after the SDF/count pipelines, per-frame readback buffers, regular lookup table and dummy storage descriptor are all ready. Initialization failure disables this stage and keeps the CPU-captured SDF + regular GPU mesher path.
- Renderer publication is gated by actual GPU mesh readiness, not only by CPU packet creation. LOD removals are staged until every key in the requested draw list has a ready GPU output (or the GPU reports an empty result); the previous active coarse cover remains drawable during SDF/count/readback/output allocation. A failed GPU build holds the previous cover and emits `LOD_DRAW_LIST_HOLD` instead of replacing it with a hole.
- `TerrainGpuProceduralSdfShader.Revision` is part of the GPU-only geometry hash. Increment it whenever the procedural SDF formula or GPU procedural material resolution changes.

Current limits and validation:
- For eligible unclipped, transition-free nodes, CPU capture allocates neither the main SDF sample array nor the per-sample material/flag array when validation is disabled. Edited nodes additionally pack only sparse density/material/flag overrides from intersecting immutable 16³ pages into a temporary three-word-per-sample payload; clean nodes use a guarded dummy descriptor. The renderer allocates SDF storage directly in the persistent GPU arena. The SDF compute writes the procedural base field plus overrides for every sample, including the halo. CPU procedural SDF evaluation and active-cell/triangle counting are skipped outside validation mode.
- The CPU reads back only two 32-bit counters per node after the corresponding frame fence. It allocates the exact vertex range and queues the node for the regular-cell mesh dispatch in a following frame. SDF sample buffers remain alive until that second dispatch completes. No full density or geometry readback occurs.
- Clipped and transition-mask nodes continue to use CPU SDF/transition capture; edited unclipped nodes now use GPU SDF with CPU-packed sparse page overrides. Procedural SDF setup failure disables the runtime SDF flag before terrain jobs are captured, retaining CPU sampling plus regular GPU meshing.
- Validation mode retains the CPU sample reference for eligible clean and edited nodes and compares topology counts. Outside validation mode GPU-generated nodes log active-cell and triangle counts without a CPU reference. Count bounds are checked against cell capacity and the Transvoxel maximum.
- Floating-point parity, shader compilation on the target driver, output-capacity overflow behavior, and seam/material behavior have not been validated on a Vulkan device. Keep the flag disabled by default until the target PC runs the count comparison and visual checks.
- GPU-generated vertex bytes/counts/triangles are added to renderer statistics when their exact count readback completes; the resident chunk reports its live generated allocation so retirement subtracts the same value.


## Sparse edited-page input for GPU SDF — 2026-12-21

Implemented on `feature/gpu-driven-terrain`:
- Unclipped source snapshots can use the GPU SDF path even when they contain edited 16³ storage blocks.
- CPU no longer evaluates procedural density for eligible edited nodes. It exports only per-sampled-position overrides from the intersecting immutable storage pages; the GPU evaluates the procedural base field and applies density/material/flag overrides before cell counting and mesh generation.
- Override records distinguish density, material and flags independently. Quantized density uses the same signed-short / 256 representation as the authoritative CPU pages.
- The per-node geometry hash includes the content hashes and coordinates of intersecting edited pages, preventing stale GPU mesh reuse after a brush changes a page.
- Clean nodes bind a small dummy override buffer, but a push-constant guard prevents the shader from reading it. Edited nodes bind a correctly sized immutable override payload until the SDF dispatch has completed.
- Dispatch diagnostics now report `proceduralEdited` separately from all `proceduralSdf` jobs.

Still CPU-owned:
- Brush falloff, smoothing neighbourhood reads, density quantization and copy-on-write page commits remain authoritative on CPU.
- Clipped source volumes and transition-mask nodes still capture their main SDF on the CPU to keep regular/transition seam sampling consistent; their regular mesh may still use the GPU mesher. Transition face sheets remain CPU-generated.
- The per-node sparse override packing is CPU work and is uploaded as a temporary immutable payload; a persistent GPU page table / residency cache is the next optimization.
- GPU SDF/edit parity must be confirmed with `RIMCLONE_GPU_TERRAIN_SDF_VALIDATE=1` on the target Vulkan device. This validation compares active-cell and triangle totals, not every density bit.

No local .NET build or Vulkan runtime test was available in this session. Treat the changes as source-integrated and pending target-device validation.

## GPU render failure containment — 2026-12-22

Implemented on `feature/gpu-driven-terrain`:

- GPU regular-mesher initialization is now an optional path. If its compute pipeline or lookup-table setup fails, the renderer disables GPU mesh/SDF capture and subsequent terrain packets use the CPU Transvoxel backend instead of aborting renderer startup.
- GPU procedural-SDF count readback, count validation/parity and output-allocation failures receive one bounded retry. A second failure releases the failed job and reports `GPU_PROCEDURAL_SDF_FAILED`.
- A failed GPU node is never classified as surface-free. The renderer continues holding the last complete active LOD cover, avoiding publication of a hole while the failed replacement is unresolved.

Validation: source changes were checked on the branch. A local .NET build, shader compilation and Vulkan runtime/validation-layer run were not available; the fallback and retry paths still require target-device validation.

## Vulkan compute-queue fallback — 2026-12-22

- Physical-device selection now prefers a graphics/present queue that also supports compute when a GPU terrain path is requested.
- A device with only a graphics/present queue remains eligible. In that case GPU terrain capture/meshing/classification is disabled before scene workers create packets, and the renderer continues through CPU Transvoxel.
- When multiple eligible devices are present, compute-capable candidates receive priority while GPU terrain is requested.

Validation: source inspection only. No local .NET SDK or shader compiler is installed in this environment; target-device queue selection and CPU fallback still require runtime verification.

## Per-node runtime CPU fallback — 2026-12-22

- After one retry, a terminal procedural-GPU-SDF failure is reported with the LOD node and transition mask.
- The scene invalidates that node's cache entry and root publication token, disables further GPU-only captures, and queues a fresh CPU Transvoxel build.
- In-flight GPU-only worker results are discarded after the backend is disabled; the command is recaptured through the CPU path.
- The previous active LOD coverage remains resident until the CPU replacement is uploaded and the connected root/transition publication is ready.

Validation: source path inspected across mesher → renderer → Program → scene → LOD coordinator. A local C# build, shader compilation and Vulkan runtime test were not possible in this environment.


## GPU count-first regular meshing — 2026-12-23

- GPU regular meshing is now the default path; set `RIMCLONE_GPU_TERRAIN_MESH=0` to force the CPU compatibility renderer.
- Procedural SDF compute is requested by default when GPU meshing is enabled; set `RIMCLONE_GPU_TERRAIN_SDF=0` to retain CPU source sampling.
- The Transvoxel regular-cell count shader now runs for **every** GPU mesh job, not just procedural-SDF jobs. CPU no longer scans every cell to count active cases/triangles or uses that count to size GPU output.
- All jobs use count-first GPU processing: optional procedural SDF → GPU active-cell/triangle count → two-counter asynchronous readback → exact persistent GPU output allocation → GPU regular-cell generation. CPU sees only two counters per node, not per-cell geometry.
- The CPU count scan remains available only with the explicit `RIMCLONE_GPU_TERRAIN_SDF_VALIDATE=1` validation switch.
- Geometry cache identity uses node/LOD/transition parameters, the procedural-field revision and the hash of only intersecting edited source pages. It no longer hashes every SDF/material sample on CPU.
- This removes two avoidable O(cells³) CPU loops from the regular GPU path. It does **not** yet remove CPU SDF capture for clipped/transition nodes, CPU face-sheet/transition meshing, CPU material packing in those cases, or CPU LOD traversal; these remain migration targets.
- Runtime acceptance is pending: Release build, shader compilation, Vulkan validation, seam checks and fixed-camera profile on target hardware are still required.


## GPU page allocator and per-node readback removal — 2026-12-24

Source implementation committed on `feature/gpu-driven-terrain`:

- Removed the previous regular-mesher loop in which the GPU wrote active-cell/triangle counters to a host-visible buffer, CPU read every node's counters, CPU allocated exact output vertex/indirect ranges, then GPU ran a later frame to emit vertices.
- Regular GPU jobs now use one command-buffer transaction: optional procedural SDF → GPU topology count into device-local per-job metadata → GPU atomic range allocation from a shared output page → GPU vertex emission into that page.
- Per-node metadata and indirect arguments are device-local. The indirect record is sized for the four Vulkan draw words plus the two internal status words written by the compute shader.
- A page-level allocator status (reserved vertex count and overflow flag) is copied asynchronously after the frame fence. CPU no longer receives per-node geometry counts or decides per-node output-buffer capacity.
- Output pages grow from aggregate page demand, split into smaller groups when the 64 MiB cap is insufficient, and fail a single unfit job into the existing CPU compatibility fallback. Shader-side per-job emission overflow is propagated into the page overflow word.
- GPU-generated replacement meshes are staged. Existing complete geometry remains active until the new output page has completed successfully; failed/released output does not replace it.
- Shared output-page lifetime is tracked across all member mesh generations, and the arena now includes `TRANSFER_SRC` usage for the asynchronous page-status copy.

### Explicitly not complete

This is only the first decoupling pass. It does **not** make the whole renderer GPU-owned:

- CPU still selects LOD nodes and records one compute-job sequence/descriptor set per node.
- CPU still captures source snapshots and uploads source/edit data; persistent GPU source-page residency and GPU page-table lookup are not implemented.
- Transvoxel transition-face extraction and the transition mesh payload remain CPU-generated.
- CPU meshoptimizer/preparation and the CPU indexed transition path remain active.
- `DrawGpuRegularChunks` and the wireframe path still iterate active chunks on CPU and issue per-mesh indirect draws. The current device's `maxDrawIndirectCount=1` prevents relying on multi-draw to hide this loop.
- GPU page allocation status is a page-level resource/overflow signal; it is not a replacement for GPU-owned LOD, visibility or active-generation tables.

### Validation state

The GitHub source changes were committed, but no local .NET build, ShaderC compilation or Vulkan runtime/validation-layer session was run here. Treat this pass as **source-integrated, not runtime-verified**. The next stage must migrate transition extraction and render visibility/submission, and must preserve the old LOD cover until the GPU-produced replacement is validated on the target device.


## Transition-node main SDF capture moved to GPU — 2026-12-24

- Removed the transition-mask restriction from procedural GPU SDF eligibility. Transition nodes now upload sparse edit overrides and evaluate their full 3D main SDF grid on the GPU, just like regular nodes.
- The CPU no longer captures a complete `(chunkCells + 3)^3` density array solely because a node has Transvoxel transition faces.
- CPU transition extraction still owns the small 2D face-sheet samples and transition-cell topology for now.
- Coarse transition vertices occasionally need a gradient from the main volume. When the main CPU array is absent, `GradientAt` evaluates only those requested coarse-point neighbor samples directly from the immutable source. This avoids recreating the entire 3D SDF volume on CPU and preserves the same negative-is-solid sign convention.
- Edited density/material/flag pages remain applied through the existing GPU override payload, while face-sheet samples and sparse page overrides both come from the same snapshot revision.

This is an intermediate split: regular-cell geometry and main 3D SDF are GPU-generated; the transition-face sheets and transition topology are still CPU-generated. Seam parity and edit-boundary tests remain required on the target device.


## GPU regular output pages and page-level indirect rendering — 2026-12-24

Committed source changes on `feature/gpu-driven-terrain`:

- The regular-mesh compute writer now emits a 32-byte vertex record: position, normal, material/flags and a stable mesh slot within its output page.
- A page owns a persistent vertex range and a six-word allocator/indirect record. GPU count and allocation reserve each member's contiguous range; a final compute pass writes one standard `VkDrawIndirectCommand` for the whole page.
- The renderer binds the shared page vertex range and records one indirect draw per active GPU output page, not one indirect draw per regular chunk. This is compatible with the tested device's `maxDrawIndirectCount=1`; it does not depend on multi-draw.
- The graphics vertex shaders consume the per-vertex page-mesh ID and an active-member bit mask. Inactive LOD members in a shared page are clipped without CPU rebuilding or copying the page.
- The regular GPU wireframe pass uses the same page draw and active-member mask.
- Page last-use serials are tracked for both frames in flight, and retired page storage is reclaimed only after all referencing frame slots have completed.
- CPU indexed transition geometry remains a separate compatibility path. GPU-only regular chunks no longer enter the CPU per-chunk draw loop.
- Transition nodes now evaluate their full main 3D SDF on the GPU. CPU still captures the compact 2D transition face sheets, constructs the transition topology and prepares those transition meshes.

### Current ownership boundary after this pass

**Moved off CPU:**
- procedural main SDF evaluation for eligible nodes, including nodes with transition faces;
- regular-cell active-case counting and triangle count;
- exact output-range allocation and vertex emission;
- indirect command generation for a regular output page;
- per-member activity filtering inside the page during vertex shading;
- regular output-page draw submission at page granularity.

**Still CPU-owned:**
- LOD hierarchy selection, balancing and active draw-list decisions;
- capture of immutable world snapshots and changed edit-page payloads;
- CPU preparation of the 2D transition face sheets and all Transvoxel transition-cell geometry;
- CPU mesh optimization and indexed rendering of transition geometry;
- construction of the page list and its active-member mask;
- page-level AABB broad-phase culling and Vulkan command-buffer recording;
- world authority, brush transactions, streaming, save/load and resource lifecycle.

Therefore this pass removes the **per-node GPU count → CPU allocation → GPU emission loop** and the **per-chunk regular GPU draw loop**, but it does not yet make LOD selection, source residency, transition extraction or visibility fully GPU-owned. CPU still submits one indirect draw per active output page; this is deliberately a smaller and bounded unit than one draw per chunk and does not rely on `maxDrawIndirectCount > 1`.

### Validation

A source-level consistency audit checked the 32-byte vertex layout, compute output stride, descriptor bindings, allocator/indirect word layout, page draw offset, active-member shader mask, two-frame page retirement and removal of the previous per-node count-readback/per-chunk GPU-draw methods.

No .NET SDK, ShaderC CLI or Vulkan runtime is available in this execution environment. No C# build, shader compilation, validation-layer run or visual seam test was performed. Treat this as **source-integrated, not runtime-verified**. The target device must validate the renderer before this path is considered accepted or the CPU transition fallback is removed.


## Sparse edited-page capture and GPU submission budget — 2026-12-24

- `TerrainTileSnapshot.CopyGpuEditOverrides` no longer scans every point in a node and performs a storage-page lookup for each point.
- It first computes the edited 16³ block range, resolves each intersecting block once, then copies only lattice points inside those edited blocks. Unedited regions remain zero in the sparse override payload.
- This preserves the current three-word-per-sample density/material/flags presence contract and the exact source sample coordinates for all supported LOD steps.
- The procedural GPU SDF submission budget is now 32 jobs per frame. Output-page transactions remain bounded at eight mesh jobs each, so the renderer can process up to four complete page groups per frame under the current budget.

This reduces redundant CPU work while preparing edited source payloads; it does **not** yet eliminate per-node override uploads. The next source-ownership step remains a persistent GPU page table that uploads each changed 16³ edit page once and resolves voxel-to-page lookup on GPU.

No build, shader compilation or Vulkan runtime validation was performed for these changes in this environment.


## Shared immutable world source for LOD captures — 2026-12-24

- `TerrainWorldData.CaptureLodChunk` no longer creates a new per-node `TerrainStorageBlock?[]` containing references copied from the world page table.
- All LOD node captures for the same world revision now reference the cached `TerrainLodSelectionSnapshot` dictionary, whose copy-on-write storage blocks are immutable for that revision.
- Each node view retains only its local block-coordinate bounds and a compact base-density-page cache. Density/material/flag reads resolve edited blocks from the shared source revision.
- The previous local-region snapshot path remains unchanged for non-LOD render tiles.
- Combined with sparse block-based edit override packing, this removes repeated per-node source-page reference arrays and avoids scanning every voxel to discover which edited page owns it.

The shared source snapshot is still CPU-authoritative. It is a preparation for GPU-resident edit-page uploads; it does not yet make the GPU own the source-page table. The first capture of a new world revision still creates one immutable dictionary copy, which is shared by all nodes at that revision.


### LOD snapshot allocation follow-up

The shared-source LOD view was tightened further:

- GPU-eligible LOD captures now allocate neither a per-node storage-block reference array nor a per-node base-density-page reference array.
- Density/material/flag reads go directly through the shared immutable `TerrainLodSelectionSnapshot`; the common base-density cache remains shared by source revision.
- Each node wrapper retains only its block-coordinate bounds and the shared source reference. CPU fallback snapshots still use the original local block/base-page caches.
- The first capture of a new source revision still creates one shared immutable dictionary snapshot; subsequent node captures reuse it.

This removes two large per-node arrays from the hot LOD capture path. CPU remains responsible for creating the one shared snapshot per revision.


## Persistent GPU source-page storage and lifetime — 2026-12-25

Implemented on `feature/gpu-driven-terrain`:

- Edited immutable 16³ source pages are packed and copied to a persistent device-local page store once per resident `(block coordinate, content hash)` version, shared by every concurrently queued mesh job that references it. Per-node buffers contain only sorted `(block key, page slot)` pairs; they no longer carry a duplicate copy of each full edited voxel page.
- Page slots are reference-counted by the GPU mesh jobs that can read them. A lease is transferred from source capture to the mesh object and is released only after the matching frame fence has completed the SDF/meshing dispatch.
- Jobs discarded before submission release their lease immediately. Jobs retried after output overflow retain the lease across rehoming and retry. A replaced or deleted source-page version is removed from the lookup map only after its last referencing job has completed.
- Freed slots are reused; the cache no longer grows monotonically with every brush revision. Its 48 MiB page-store allocation remains stable after first use and is not repeatedly reallocated or uploaded wholesale.
- Disposal checks that no source-page leases or resident version-map entries remain, making leaked references visible instead of silently invalidating storage.

Scope boundary:

- The per-node compact page-reference table is still assembled on CPU from the immutable authoritative snapshot and uploaded as a small job payload. The global GPU coordinate-to-page table, GPU node/generation buffers, and GPU-side page residency decisions are not part of this source-page-lifetime step.
- The page store has 1024 reusable slots (48 MiB). This is a bound on simultaneously referenced immutable page versions, not a lifetime limit across edits; pages become reusable as soon as all compute readers have completed.
- No local .NET build, ShaderC validation or Vulkan runtime test was available in this environment. This change is source-integrated and its synchronization still requires target-device validation with Vulkan validation layers.


## Shared GPU source table and node records — 2026-12-25

Implemented on `feature/gpu-driven-terrain`:

- Every immutable `TerrainLodSelectionSnapshot` owns one dense GPU page table. Its linear address is `blockX + blocksX * (blockY + blocksY * blockZ)`; the shader no longer binary-searches a CPU-built per-node list.
- The table is allocated and cleared with a GPU fill. CPU uploads only its generation/dimension header and contiguous X rows whose page-slot mapping changed. Before an in-place row write, the upload command buffer inserts a compute-read → transfer-write dependency for the table, preventing a later frame from modifying it while an earlier SDF dispatch is still reading it. A node therefore does not upload a separate copy of its page-reference list.
- Page payloads are still lazy: each node acquires only edited 16³ pages intersecting its SDF volume and halo. The same source page is uploaded once while resident and shared by overlapping jobs.
- Dense table entries pack a 9-bit page slot and 23-bit slot generation. The generation array is stored in the tail of the same persistent page-data buffer; the shader rejects a stale slot entry before reading the payload.
- A 26-word per-node SSBO record carries the SDF sampling origin/stride, world dimensions, source-table generation, source revision and node generation. The procedural SDF shader reads it directly rather than receiving the full per-node parameter block in push constants.
- Page slots retain per-mesh leases until the corresponding frame fence. Slot reuse increments its generation. Source tables remain cached while referenced and a small idle set is trimmed only after staging uploads have completed.
- Temporary source/node allocations are placed on a deferred-free queue when an upload may still target them; the arena returns their ranges only after its staging fence completes.

Resource bounds:

- The default world page table has 584,647 entries, approximately 2.23 MiB plus its small header.
- The page-data arena has 512 reusable 16³ slots (24 MiB + 2 KiB for the generation words). This bounds *simultaneously referenced page versions*, not the number of edits over the lifetime of the world.
- Up to two idle source tables are retained for reuse. Active tables are never evicted while a mesh lease is alive.

Still CPU-owned:

- `TerrainWorldData` and copy-on-write source snapshots remain authoritative.
- CPU still discovers edited blocks within a node's bounded page range, uploads changed page payloads and writes changed dense-table rows. GPU now resolves the page address and applies density/material/flag overrides; full GPU streaming and residency selection are not implemented.
- The per-node dispatch record is currently uploaded per mesh job. Persistent GPU node hierarchy, GPU LOD traversal/selection and a GPU-owned active-generation table remain later work.

Validation boundary:

- Source-level descriptor and buffer layouts were cross-checked: 10 descriptor bindings (0–9), 26 node words, 12,288 words per edited page and a 512-entry generation tail.
- The local environment did not provide the .NET SDK or a standalone GLSL compiler, so this commit has not been built or run against a Vulkan device here. Keep runtime/validation-layer and seam checks as the final acceptance gate.

## Unified GPU batch mesher — 2026-12-25

Source implementation added on `feature/gpu-driven-terrain`:

- The renderer now uses a dedicated `TerrainGpuBatchMesher`; the previous `TerrainGpuRegularMesher` entry point and its single-node emit/allocation shader path were removed.
- Pending nodes are grouped into shared output-page batches. One page is limited to 32 node slots because the active-member mask is one 32-bit word. A frame may prepare up to 256 nodes (at most eight page batches).
- Before the frame's upload queue is submitted, the mesher packs each batch's node records, job metadata and all sample/transition payloads into three contiguous SSBO ranges. The shader indexes a node with `gl_WorkGroupID.y`; the X dimension processes that node's cells/samples.
- Every batch uses one descriptor set and one stage sequence: optional procedural SDF sampling, GPU cell/transition classification and triangle counting, one 32-lane exclusive prefix scan, GPU geometry emission and page finalization. The prefix scan assigns non-overlapping vertex ranges to all nodes in the batch.
- Output capacity is not reserved per node. The batch scan computes the exact aggregate vertex demand. The output page begins at 256 KiB, grows up to 64 MiB and reports aggregate overflow. The CPU then retries the retained inputs in a larger page or splits the group; a single node that cannot fit at the page cap falls back to the CPU compatibility mesher.
- No per-node geometry counts or per-node allocation decisions are read back. After the frame fence, only the two-word status for each output page is consumed. The finalizer validates each node's emitted vertex count on the GPU before it enables the page's indirect draw.
- Batches retain their immutable sample payloads and edited-source page leases until the matching page succeeds or falls back. A failed capacity attempt can therefore be retried without re-capturing the world or re-running CPU source sampling.

Ownership boundary after this pass:

- GPU owns the batch SDF dispatch for eligible procedural nodes, regular and transition cell classification/counting, batch prefix scan, output-range allocation, geometry emission, emitted-count validation and page indirect finalization.
- CPU still owns authoritative world snapshots, camera LOD selection/publication, edited-page residency discovery and payload uploads, node-record construction, batch grouping, descriptor allocation, bounded retry/split policy, page-level status readback and Vulkan command submission.
- CPU records a fixed small stage sequence per page batch, not a descriptor set, dispatch chain or geometry-count readback per node. The upper bound is eight batches per frame with the current 256-job budget; lowering CPU overhead further requires combining different source-table/output-page groups into a larger global dispatch, not raising per-node allocations.

Validation boundary:

- Static source checks confirm 29-word node records and 5-word job records match the GLSL layouts, sample offsets are expressed in sample records, and count/emit use the same per-node indexing.
- The active batch path is source-integrated only. No .NET build, ShaderC compile, Vulkan validation-layer run, visual Transvoxel seam parity test or overflow/retry runtime test has been completed here. Do not treat Stage 2 as accepted until those checks pass on the target device.

## GPU LOD system — 2026-12-25

Implementation added on `feature/gpu-driven-terrain`:

- A source-revision worker constructs a complete immutable octree once when world data or maximum LOD changes. It stores parent/child/root indices, world-space cell bounds, conservative surface error, edit/topology constraints and approximate-empty validation flags. Camera updates do not rebuild or walk this hierarchy on CPU.
- `TerrainGpuLodSelector` retains that hierarchy and its split/previous-split state in GPU buffers. Camera/projection changes update push constants only. The GPU evaluates split decisions top-down, one octree depth per dispatch, with hysteresis.
- The GPU performs iterative 2:1 balancing with ping-pong state and face-quadrant neighbour probes, then computes the six Transvoxel transition bits and compacts selected surface leaves.
- GPU priority is accumulated into 16 bounded bins with 256 requests per bin. Edited/forced nodes and near-camera/high-error nodes receive higher scores. Overflow is reported rather than growing buffers without limit.
- The existing coarse page generations stay active while finer nodes are asynchronously captured, meshed and uploaded. Existing root-wise publication replaces a root only after its requested replacement cover is ready.
- CPU no longer runs `TerrainLodSelectionWorker` when the Vulkan compute selector is available. It consumes compact selected-leaf keys and bounded priority requests only to enqueue source/mesh work. The CPU selector remains the fallback on devices without a compute queue or a valid GPU selector.
- Source capture and page discovery moved off the render thread: the bounded LOD mesh-worker channel (96 queued requests, 4 workers) receives an immutable `TerrainLodSelectionSnapshot` and node key. A worker builds a small halo tile view, resolves only the intersecting immutable edited blocks, and returns a pooled, globally-key-sorted `(page-table key, block reference)` request list with the mesh packet. The renderer does not call `TryGetStorageBlock`; it only acquires leases and uploads changed contiguous page-table rows/payloads through Vulkan. This avoids synchronous tile/block discovery per selected node during camera updates.
- Hierarchy build failures are returned to the scene with diagnostics and bounded exponential retry (100 ms to 5 s); a failed rebuild no longer leaves a source revision permanently stuck as requested.

Current CPU responsibilities are limited to:
- one source snapshot and one immutable hierarchy description per source revision/configuration;
- frame camera/projection constants and Vulkan command submission;
- consuming selected leaf IDs and prioritised missing-source requests;
- immutable tile view capture and mesh preparation through the bounded worker queue;
- Vulkan source-page lease management/upload and root-wise coarse-to-fine publication.

Validation boundary:
- Static layout and source-flow checks are possible, but no .NET build, ShaderC compilation, Vulkan validation-layer run, runtime camera sweep, 2:1 adjacency assertion, transition-seam parity test or page-pressure test has been performed in this environment. Stage 3 is not accepted until those target-device checks pass.


## GPU memory pressure guardrails — 2026-12-25

The previous allocation pattern could reserve 64 MiB arena segments for small terrain uploads, allocate a 48 MiB edited-page store up front, and allow an output page to grow to 64 MiB. This can exhaust dedicated or shared device memory on lower-budget GPUs even when the live geometry payload is much smaller.

Current source limits:

- Terrain arena segments now use a 16 MiB default allocation granularity. Larger individual ranges still request the next power-of-two segment required by that range.
- After the staging pool confirms uploads are complete, fully empty arena segments beyond one warm segment are released. A segment with any live partition is never released.
- GPU output pages are capped at 16 MiB. Aggregate overflow continues through the existing retry/split path; a single node that cannot fit the cap follows the CPU compatibility fallback.
- The edited source-page cache is bounded to 512 simultaneously referenced page versions (24 MiB payload plus generation words), with a matching 9-bit slot / 23-bit generation encoding in GLSL.
- Arena creation and release now log segment size, reserved/free bytes, partition count and allocation failure details.

These are local allocator guardrails, not a complete physical-device memory budget. The arena can still grow as active geometry residency grows, and VMA allocations can still fail when the device heap is genuinely exhausted. The next target-device trace must include GPU device/heap data and the new `GPU_ARENA_SEGMENT_CREATED`, `GPU_ARENA_SEGMENT_RELEASED` and `GPU_ARENA_ALLOC_FAILED` events.

Validation boundary: source-level size/encoding checks only. No local .NET build, GLSL compile or Vulkan target-device memory-pressure test was possible in this environment.
