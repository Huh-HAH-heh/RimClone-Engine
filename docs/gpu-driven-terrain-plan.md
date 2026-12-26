# GPU-driven terrain implementation plan

Status: phased implementation in progress  
Target branch: `feature/terrain-gpu-rework`  
Base: `main` at `97710ea45aff88b7a97e7f4e875c3e33172188fc`  
Scope: move the expensive terrain preparation, visibility selection and draw submission to the GPU while minimizing CPU↔GPU synchronization and transfers. Preserve the CPU world model and a working non-mesh-shader fallback.

Source-data requirements are specified independently in [terrain-source-data-spec.md](terrain-source-data-spec.md). The source format is authoritative; render geometry and physics representations are derived caches.
GPU page format, upload, residency and eviction decisions: [terrain-gpu-page-format-and-residency.md](terrain-gpu-page-format-and-residency.md).

## Current execution status — 2026-12-26

### Runtime findings and corrections from the 2026-12-26 GPU run

The first target-device run reached Vulkan initialization and recorded all 16 mesh-page builds, but **terrain drawing was intentionally gated off** by startup density validation. The reported 40.2 FPS is therefore not a measurement of the completed GPU terrain renderer: the GPU timestamp windows showed terrain=0 ms because no terrain draw was submitted.

The validation report isolated the only failing group to the three shifted-volume overlap comparisons. Base-field, brush, cave, fine/coarse clipmap and shared-lattice checks were within their existing numeric tolerances. The old overlap check nevertheless required bit-for-bit equality for independently evaluated floating-point samples. It now uses the same 0.02 density tolerance as the other reference checks, while separately reporting exact-bit mismatches, maximum numeric error and per-axis mismatch counts. A mismatch larger than the tolerance still blocks terrain publication.

The CPU reference comparison now runs on a background task after its GPU readback fence completes. The render thread keeps the captured clipmap mapping and readback buffer immutable until that task finishes; it does not block on the CPU comparison in the frame loop.

The user's AMD device reported maxDrawIndirectCount=-1. The Brutal binding exposes the Vulkan unsigned 32-bit limit as a signed int, so -1 is the UINT32_MAX sentinel, not a zero/unsupported limit. The indirect-page batch policy now treats negative values as larger than the fixed 16-command array. With multiDrawIndirect=true, the effective batch is 16; without that feature, it remains one fixed GPU-generated command per call. Neither path enumerates terrain pages on the CPU.

Frame pacing now prefers MAILBOX presentation when supported and when the surface can provide at least three swapchain images. Otherwise it uses the mandatory FIFO mode. Existing settings migrate to a 60 FPS software cap, and the display settings page exposes the cap. The limiter uses Glfw.WaitEventsTimeout, not a sleeping worker or busy spin. Acquire, submit and present CPU durations are now separate profiler stages so the next run can identify where frame time is spent.

**Acceptance is still pending.** The 2026-12-26 run ended with 40.2 average FPS and a 1.7 s maximum frame interval; the next run must show DENSITY_GPU_VALIDATION status=PASS, GPU_MESH_POOL_READY ... indirectBatchSize=16, SWAPCHAIN_READY, non-zero terrain GPU timestamps, and the new acquire/present timing columns. No stable 60 FPS result has been established yet.

### GPU LOD coverage is still deliberately limited

The active GPU clipmap has two levels only: 64 cells at 1 m spacing (64 m extent) and 64 cells at 2 m spacing (128 m extent). It does not yet provide 4 m / 8 m / 16 m / 32 m rings across the 4.6 km world. The 2:1 transition geometry at the 1 m / 2 m boundary is also not implemented. Therefore the current GPU path is not yet a complete world-scale LOD renderer; do not describe the fixed two-level clipmap as full-world LOD. The next LOD milestone is to validate the existing 2:1 transition first, then generalize clipmap storage, page budgets, culling and transitions to farther rings.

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
- Two frame slots, each with its own primary command buffer, fence, image-acquired semaphore and depth attachment/framebuffer set.
- Present-completion semaphores remain indexed by swapchain image, so they are not reused merely because a frame-slot fence signaled.
- Mesh buffers are retired against the last-use serial recorded independently for each frame slot; a buffer is destroyed only after both relevant slot fences have completed.
- Per-slot Vulkan timestamp query pools measure frame, sky, main terrain, overlay and GUI GPU intervals.
- Timestamp results are consumed only after the matching slot fence signals, without the query WAIT flag or a separate readback stall. Results are aggregated into one diagnostic line per 120 samples.
- Physical-device diagnostics now include graphics-queue timestamp support, valid timestamp bits and timestamp period.

GPU-driven rendering source integration added on 2026-12-26:
- Surface Nets compute maintains a world-space AABB for every fixed GPU mesh page using ordered-float atomic min/max. No vertex/index or bounds readback is used.
- A dedicated compute pass derives the camera frustum and planet-curvature expansion on the GPU, tests all 16 fixed page bounds, and writes visibility to each indirect command's instanceCount.
- Graphics submits the fixed 16-command array through bounded indirect batches. multiDrawIndirect is optional: when enabled the signed-boundary maxDrawIndirectCount is interpreted correctly and capped to the 16 available slots; without it, commands are submitted one at a time. No CPU chunk/page traversal is used.
- The main application loop no longer calls UpdateCameraLod, uploads CPU terrain packets, sets a CPU active-chunk draw list, or submits CPU terrain/wireframe geometry.
- The legacy CPU LOD selector and Transvoxel worker tasks now start lazily only if the dormant CPU LOD API is invoked; the GPU-driven application loop leaves those workers unstarted.
- GPU culling and mesh generation share the persistent device-local vertex/index/indirect/bounds buffers. Page retirement conservatively waits for both frame-slot serials of the shared indirect pool.
- CPU sends only camera/gameplay values and records Vulkan command buffers; it does not test or enumerate terrain pages.

Still not implemented or accepted:
- Multi-material command groups: the GPU density and vertex formats do not yet contain material IDs, so the current GPU terrain has one material group.
- GPU LOD selection and the 2:1 transition geometry between the existing 1 m / 2 m clipmaps.
- Meshlet payload, mesh-shader path and material-aware visibility grouping.
- Runtime acceptance of the compute shader, indirect commands, synchronization and target-device memory/performance.

The CPU indexed renderer APIs remain in the repository but are dormant: the main application loop does not invoke them and there is no automatic CPU draw fallback. The source integration has not been built or run on a Vulkan device in this environment; acceptance still requires a local .NET build, ShaderC/Vulkan validation-layer run, and a fixed-camera GPU profile.

Implemented on this branch before beginning the GPU backend:
- Correct-run performance analysis: `docs/performance-analysis-2026-12-20.md`.
- Once-per-second resource sampling plus fixed atomic per-stage timing counters; CSV distinguishes missing mesh packets from capture backlogs.
- Timings for SDF sampling, Transvoxel extraction, worker queue/build, mesh optimization, brush/preview, VMA upload, command recording, pure frame-fence wait and post-fence drains.
- Geometry preview no longer displaces vertices independently per patch; Paint remains previewable.
- Changed-SDF root patches plus an LOD-scaled halo are grouped for atomic publication and remain grouped until the accepted source revision is fully published.

Phase 0/1 plus the GPU visibility/indirect-submission source path are integrated, but they remain unaccepted until built, validated and profiled on the target Vulkan device. The GPU path is mandatory in the main loop; missing multiDrawIndirect support selects fixed one-command indirect submissions instead of switching to CPU terrain traversal.

## Fresh LOD publication correction — 2026-12-20

- Root-wise publication now includes the union of new selector roots and roots represented by the old active draw list. Roots that disappear from the new selector because they are surface-free receive empty target buckets; those buckets participate in the same transition/edit publication group and retire old geometry instead of leaving it active indefinitely.
- Diagnostic event: `LOD_RETIRED_ONLY_ROOTS`.
- Completed packet publication limit was raised from 8 to 24 per frame. This is a throughput cap, not a quality reduction. Validate frame-time spikes and heap growth in the next run before raising it further.
- The two-color triangle wireframe is intentionally two passes: red hidden edges with depth testing disabled and cyan visible edges with depth testing enabled. The overlay expands each triangle to three line segments and runs both passes, so performance comparisons must record whether wireframe is enabled.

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
- Current frame loop waits on one `_frameFence` before recording the next frame. This is a clear serialization point.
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

The first code changes should be limited to Phase 0 and Phase 1:
1. Add a compact renderer capability/metrics snapshot (including queue family and optional feature support).
2. Add timestamp query infrastructure with delayed result consumption.
3. Refactor frame synchronization into a two-slot frame context ring, with correct per-slot acquire/present/fence ownership.
4. Add upload staging ring only after frame contexts correctly track reuse.
5. Add tests/diagnostics proving resources are not reused before completion.
6. Capture a baseline report before and after the frame-ring change.

Do not start by porting the entire procedural terrain to GLSL. First make timing and synchronization trustworthy, then GPU-driven submission, then meshlet payload/culling, and then GPU meshing. This sequencing reduces the number of simultaneous failure sources and gives a measurable result at every step.


## GPU-driven rendering integration — 2026-12-26

The renderer's terrain visibility work is GPU-owned. Surface Nets computes per-page bounds; the culling compute shader calculates the six planes from camera constants, computes the planet-curvature expansion, and toggles the instance count in the indirect buffer. The graphics pass submits the fixed 16-command array in batches bounded by the selected device's reported limit. When multiDrawIndirect is available, the batch is capped at 16; otherwise 16 single-command indirect calls are used. The CPU does not visit pages. The binding exposes the Vulkan unsigned maximum draw count as signed -1 on the reported device, which is treated as the UINT32_MAX sentinel. The culling pass does not read geometry, page lists or visibility results back to CPU.

The main loop retains CPU editor/world-source operations and camera input, but does not invoke the legacy CPU LOD selector, publish CPU terrain meshes, enumerate active chunks, or decide which pages are visible. The CPU indexed-renderer implementation remains dormant for now, not an automatic fallback.

Material grouping is currently one group because there is no GPU material-ID source/vertex channel yet. The 1 m / 2 m transition seam is still incomplete. No runtime acceptance is claimed until the target Vulkan device builds and passes validation/profile runs.


## Renderer reset — 2026-12-26

The runtime world-rendering path has been deliberately disabled on
`feature/terrain-gpu-rework` before the rewrite. The Vulkan shell still acquires
and presents swapchain images, clears color/depth, and renders ImGui so the
window, menus and diagnostics remain usable. It does **not** dispatch terrain
density or visibility compute, build Surface-Nets pages, submit sky/terrain
draws, or allocate `TerrainGpuDensityStorage` and its large GPU resources.
Existing terrain source/edit and camera/UI code remains in place; it is not a
rendering fallback. Startup logs emit `WORLD_RENDERING_DISABLED` and no longer
claim that the GPU clipmap renderer is active.
