# GPU source pages, residency and adaptive quality

Status: architecture decision for the terrain rewrite  
Target branch: feature/terrain-gpu-rework  
Related contract: [terrain-source-data-spec.md](terrain-source-data-spec.md)

## 1. Decision

Use a **sparse adaptive signed-distance brick tree** as the source representation and a **persistent physical page pool** as its GPU-resident runtime form.

The logical source is an 8-way hierarchy of 3D regions. Uniform empty/solid regions do not allocate sample payload. Regions that need detail reference fixed-layout 3D bricks. A parent may retain a coarse fallback brick while its children contain finer data. The hierarchy is independent of camera LOD and independent of the surface mesher.

GPU memory is a cache of logical source pages, not the only durable copy of the world. The disk/save representation stores compressed logical pages and edit history. At runtime, hot source pages remain in device-local GPU memory until no consumer needs them and the residency budget requires their slots.

Separate four resources:

1. **Source hierarchy:** object roots, child links, classifications and geometric-error bounds.
2. **Source brick pool:** signed distance, materials and flags.
3. **Derived geometry pool:** generated vertices, indices and meshlet/cluster metadata.
4. **Staging/readback rings:** bounded transfer memory; never the long-lived source store.

Do not allocate a separate Vulkan buffer or image for every page. Allocate a small number of large device-local pools and suballocate fixed-size slots.

## 2. What information represents a 3D object

### 2.1 Volume/object descriptor

Every independent volumetric object or terrain volume has a stable descriptor:

- 64-bit stable object/volume ID;
- local-space bounds and root hierarchy handle;
- object transform and inverse transform;
- source revision and save identity;
- default material/flags and material palette reference;
- conservative bounding information;
- source-quality policy (minimum feature size and error limits).

The world's terrain can be one large volume. A cave system, detached rock, building or destructible object can be another volume or a region in a shared volume. Object transforms do not require rewriting every sample. Start with rigid transforms and uniform scale; define correct distance scaling before allowing non-uniform scale.

### 2.2 Signed distance field (SDF)

The primary geometric signal is a scalar field sampled in 3D:

- preserve this project convention: **positive = solid, negative = air, zero = boundary**;
- the field approximates signed distance in a band around the boundary;
- arbitrary world/object-local positions can be sampled by hierarchy traversal and interpolation;
- the gradient is derived from neighboring samples for normals, ray queries and collision response;
- far from the surface, the field can be clamped to a narrow band while hierarchy nodes retain conservative solid/air bounds.

An SDF naturally represents tunnels, overhangs, caves, closed internal voids and disconnected solid components. A heightmap cannot.

The source also permits compact analytic leaves for simple primitives or procedural regions. Complex CSG/boolean composition is compiled or baked into the same effective SDF pages; do not execute an unbounded expression graph for every sample during every render pass. The resulting field is the common query surface for meshing and physics.

### 2.3 Surface attributes

Keep attributes separate from the distance samples so density-only compute passes do not fetch unrelated data:

- material ID per cell, initially 16-bit logical IDs with a per-page palette/8-bit palette indices where possible;
- 16-bit gameplay/physics flags per cell;
- optional sparse material blend weights for genuinely blended boundaries;
- object/material identity and source revision in page metadata.

Uniform material pages can omit the per-cell material payload and use the page default. Use a direct 16-bit channel only when a page exceeds its palette or needs it. Do not expand every cell to a wide material structure.

The mesher samples/chooses attributes at the surface crossing and propagates them to generated vertices/triangles. Material IDs and flags must exist on the GPU; a single hard-coded render material is not the target format.

## 3. Logical hierarchy

Use an **8-way sparse octree** (or an equivalent linearized 8-child hierarchy) per volume.

Each internal node stores:

- child mask (which of the eight octants exist);
- base index of its contiguous child range;
- optional resident page slot for a coarse fallback;
- slot generation;
- conservative minimum and maximum signed distance;
- maximum geometric approximation error;
- node flags/classification.

A compact 32-byte GPU node is the initial layout candidate:

| Field | Type | Meaning |
|---|---:|---|
| childBase | uint32 | first child in the compact child range |
| childMask | uint32 | existing children among eight octants |
| pageSlot | uint32 | resident coarse/fallback page or invalid |
| pageGeneration | uint32 | prevents stale slot reuse |
| minSignedDistance | float32 | conservative lower bound |
| maxSignedDistance | float32 | conservative upper bound |
| maxGeometryErrorMeters | float32 | maximum surface approximation error |
| flags | uint32 | node type, residency and feature constraints |

Children are compacted in octant order. The child index is:

childBase + popcount(childMask & ((1u << octant) - 1u)).

The exact C# and GLSL declarations must share one tested layout/stride definition. The tree traversal derives the node's coordinate and level from the root and octant path; do not store redundant XYZ on every node unless profiling proves that it is faster.

Node classes include uniform solid, uniform air, internal node, sampled SDF brick and optional supported analytic primitive.

A node may have both children and its own coarse page. That page is the fallback while one or more finer child pages are absent or being uploaded. A missing child must never create a visible hole: traversal uses the nearest resident ancestor and adds a request for refinement.

Adjacent surface-bearing leaves must obey a 2:1 level-balance rule (or a separately proven transition scheme). Coarse/fine continuity is a correctness property of the source hierarchy and mesher, not a camera-dependent patch.

## 4. Physical source-page payload

### 4.1 Initial page shape

Use a fixed page with **16 × 16 × 16 core cells** and one ghost-sample layer around the core. This is the initial benchmark candidate, not a sacred constant.

- Core cell grid: 16³.
- Core distance-sample lattice: 17³ corner samples.
- Distance lattice including one halo sample on all sides: 19³.
- Material/flag cell channels: 16³.
- Page spacing: s = s0 × 2^L, where s0 is a configurable volume base step and L is the hierarchy level. The format must allow finer levels as well as coarser levels.

The one-sample halo supports central-difference gradients and border queries. If a mesher or brush kernel needs a wider neighborhood, enlarge the halo for that page format version or fetch the neighboring page; never treat ghost values as separately editable source samples.

### 4.2 Channels and packing

Initial runtime payload:

| Channel | Logical format | Purpose |
|---|---|---|
| SDF | signed 16-bit integer | compact distance samples |
| Material | 8-bit palette index, optional | material per core cell |
| Material palette | small array of 16-bit IDs | maps compact index to world material ID |
| Flags | 16-bit bit field per cell | physical/gameplay/terrain behavior |
| Page header | aligned metadata | origin/level/revision/quantization/error/bounds |

SDF values are clamped to a per-page narrow band [-B,+B] and quantized with a page scale. For example:

encoded = round(clamp(distance / B, -1, +1) * 32767)

decoded = encoded * (B / 32767).

Store B, quantization error and approximation error in the page header. The sign remains valid outside the narrow band; hierarchy min/max bounds allow large uniform volumes to be skipped without walking every sample. Choose B as a small multiple of the page spacing and validate it against brush kernels, ray traversal and collision queries.

A page with a single material can omit the material array entirely. A palette overflow uses a direct 16-bit material array. Material blending is an optional extension, not a mandatory cost on every page.

For the initial 16³ page with a 19³ int16 SDF lattice, a direct int16 material channel and int16 flags, the uncompressed payload is approximately 30 KB before headers/alignment. Palette-indexed or uniform-material pages reduce this. Use this estimate when sizing the pool; measure actual page distributions before freezing the production budget.

The GPU layout is structure-of-arrays across large pool buffers:

- SDF pool;
- material-index/palette pool;
- flag pool;
- page-header pool.

A compute pass that only evaluates density should not load material/flag bytes. Use SSBO/storage-buffer addressing as the baseline; use storage images only where measured access patterns and format support show a benefit.

### 4.3 Source quality is not render LOD

Every page/node carries or derives a conservative quality summary:

- maximum surface-position error in world meters;
- maximum normal-angle deviation;
- minimum representable feature width / topology-risk marker;
- material-boundary marker;
- source revision and level.

Refine the source hierarchy when the approximation error is too high, normals change too quickly, a thin wall/tunnel/clearance may disappear, a material boundary is crossed, topology cannot be proven safe, or a gameplay/physics/editing consumer requests more detail.

Coarsen only when all relevant limits are satisfied. A region with a thin wall, narrow tunnel, high-curvature corner, material boundary or uncertain connectivity remains refined even when it occupies very little screen area. Prefer a coarse node only when it preserves the same meaningful solid/air connectivity and stays within its geometric/normal error budget.

Camera screen-space error chooses which already-valid source representation to render; it must not delete fine source pages. Use separate source, render and collision quality budgets. Coarse display geometry is a derived approximation, never a destructive rewrite of the authoritative field.

No sampled representation can recover a feature that was never present in the imported/procedural source. The world format therefore declares a minimum supported feature size/base step, and tests prove that features at or above that threshold survive refinement/coarsening.

Use hysteresis: the threshold for coarsening is stricter than the threshold that triggered refinement. This avoids pages oscillating between levels when the camera or error estimate moves near a boundary.

## 5. How data gets into GPU memory

The GPU does not directly open arbitrary world-save files. The CPU must perform file I/O and prepare transfer payloads. The CPU must not perform the expensive per-sample terrain evaluation or geometry generation on this path.

### 5.1 Demand and request feedback

1. GPU traversal/render selection checks the hierarchy and resident page slots.
2. If a required child page is missing, the GPU uses the nearest resident ancestor as fallback.
3. GPU appends a compact request containing volume ID, hierarchy key/level, source revision, priority and reason (view, edit, physics, gameplay).
4. Requests are deduplicated by a per-node request epoch/bit. The bounded queue has an overflow counter and deterministic retry behavior.
5. A compact request list is copied to a readback ring and consumed asynchronously after its fence/timeline value completes. Do not read back source samples or geometry.

Requests are sparse feedback, not a full CPU traversal of the world every frame.

### 5.2 CPU I/O and upload

1. CPU resolves requested logical page keys to compressed save/source payloads and reads only the requested pages.
2. CPU validates page ID, revision, checksum and expected payload size, then decompresses into the transfer format. Compression codec is an implementation detail; benchmark before choosing one.
3. CPU writes payloads into a persistently mapped, multi-segment staging ring. A segment is reused only after its previous GPU transfer value has completed.
4. Vulkan copy commands transfer payloads into preallocated device-local page pools.
5. Explicit transfer-to-compute/read barriers make the bytes visible to source-query and meshing passes.
6. Only after the payload is valid does the page-table entry publish the physical slot and matching generation. A stale page revision is rejected.
7. The parent fallback can be retired from the active render choice only after the required child pages and their transition data are resident and valid.

Begin with one graphics+compute+transfer queue and one timeline-semaphore retirement domain if the selected device allows it. This minimizes ownership-transfer complexity. A dedicated transfer queue can be added after measurements justify it; then track queue-family ownership and completion values separately.

No vkAllocateMemory/CreateBuffer per brick. Use a few large device-local pools suballocated into fixed physical slots. This avoids allocation churn and makes residency bounded and observable.

## 6. GPU memory residency and eviction

Logical page identity and physical GPU slot are different things:

- logical key: (VolumeId, level, Morton/path coordinate);
- physical slot: pool index plus generation.

The page table maps logical nodes to currently resident physical slots. The same logical page can be evicted and loaded into a different slot without changing its identity.

Keep a page resident while any consumer needs it. Pin/reason sources include:

- visible or soon-to-be-visible camera coverage;
- active edit/brush region and its kernel halo;
- physics/collision working set;
- gameplay simulation or selected object;
- parent fallback required for a pending transition;
- pending upload or in-flight GPU use.

When explicit demand disappears, move the page to a **warm cache** rather than immediately freeing it. Retain it while budget allows so camera movement back to the region does not cause reload thrashing.

Evict only when all of the following are true:

1. no consumer pin/request requires the page;
2. it is not the required fallback for an incomplete transition;
3. its dirty source state is persisted in the edit journal or flushed to backing storage;
4. no queued upload or GPU command can still reference its slot;
5. the GPU completion timeline has passed the last submission that could read it;
6. memory pressure or an explicit unload policy justifies reclaiming the slot.

Under pressure, select the lowest-priority, oldest unpinned warm page. Do not evict in-use pages simply because the camera moved one frame away. Add hysteresis to residency just as to source refinement.

When a slot is retired:
- invalidate its page-table mapping first;
- advance its generation so stale handles cannot alias a new page;
- wait for the retire timeline value;
- then return the slot to the free list.

Initially use one submission queue so a single monotonically increasing timeline can conservatively protect all earlier page uses. If multiple queues are introduced, the slot is reusable only after the completion value for every queue that could reference it has passed.

Keep source and derived geometry residency independent. A surface mesh may be evicted and regenerated while its source SDF remains resident. A source page can leave GPU memory only after its consumers are gone and the durable source/edit state is safe. Geometry eviction must never erase source information.

## 7. Persistence and edits while pages are resident

The GPU holds the active working copy; the save store/edit journal provides durability and streaming reload.

- Every committed edit has an ordered operation, affected bounds, object/page IDs and source revision.
- GPU applies the operation to resident pages and marks precisely intersecting pages plus the required halo dirty.
- Missing affected pages are requested before the edit is committed there, or the operation is retained in the journal and replayed when they become resident.
- The journal is durable before a dirty page is eligible for eviction.
- For imported/raw page payloads that cannot be reconstructed from operations, schedule an infrequent page flush/readback on save or eviction. Never perform a whole-world readback every frame.
- Revisions prevent an old streaming/upload result from overwriting a newer edit.

This permits the CPU to keep compact metadata and I/O buffers rather than a second full dense copy of the world.

## 8. Derived geometry and vertex generation

The source page format deliberately does not store render vertices.

The GPU geometry pipeline consumes resident source pages and produces a separate persistent geometry/cluster pool. Geometry pages are keyed by source-page revisions and extractor settings; unchanged source revisions reuse their existing geometry.

Recommended first extractor to evaluate: **adaptive Dual Contouring** over the 2:1-balanced hierarchy. It uses SDF edge crossings and gradients (Hermite data) and solves a local QEF, which is useful for preserving sharp edges/corners while keeping smooth regions compact. Compare it against Surface Nets on the exact same source fixtures before committing; the source format must not depend on either implementation.

Variable output is handled on GPU by classify/count → prefix-sum/allocation → generate. Capacity overflow is reported and retried/split; no silent truncation. The output can be grouped into meshlet/cluster pages for GPU culling and indirect draw. The camera changes selection, not source data, and does not force re-upload of unchanged geometry.

## 9. Physics path

Physics is another consumer of source pages and participates in residency:

- A GPU-capable physics/query path samples SDF, gradient, material, flags and object ID directly from resident pages.
- A CPU-only physics engine gets localized, asynchronously produced collider data for active bodies/nearby regions. It must not request a full-world source readback.
- Physics has its own collision-quality/error policy and can retain coarser collision pages while visual detail refines.
- Active contact/query regions pin source pages. Dirty revisions invalidate only affected collider caches.
- Visual mesh LOD is never the sole collision truth.

The adapter can be added later without changing the source-page schema.

## 10. First implementation sequence

Do not begin by implementing the full mesher. Validate the information format and residency lifecycle first.

### Stage A — page format and CPU reference

- Add versioned object/node/page header structs and one matching C#/GLSL layout test.
- Implement CPU encode/decode for 16³ bricks, 19³ SDF sample lattice, material palette and flags.
- Add deterministic fixtures for sphere, box, tunnel, cave, overhang, thin wall and detached solid.
- Validate quantization, halo values, page coordinates, world transforms and revision checks.

### Stage B — persistent GPU pool

- Allocate a small fixed device-local SDF/attribute pool and a device-local hierarchy/page-table buffer.
- Upload a handful of known pages through a persistently mapped staging ring.
- Query those pages in a compute shader and compare selected samples/gradients to the CPU reference.
- Prove that page slots remain resident across frames and no allocation/upload occurs for unchanged pages.

### Stage C — request and fallback path

- Add GPU missing-page feedback, deduplication, overflow counter and asynchronous compact readback.
- Request child pages while using a resident parent page as fallback.
- Stream, publish and retire page-table entries with generations and explicit barriers.

### Stage D — residency under motion and pressure

- Add camera/edit/physics pin reasons, warm-cache retention and budget-driven eviction.
- Move the camera away and back: pages must be reused if retained.
- Force memory pressure: only unpinned pages may be evicted, and no in-flight GPU use may be freed.
- Confirm dirty edits survive eviction and reload.

### Stage E — quality and edits

- Add feature/error-based source refinement and hysteretic coarsening.
- Prove narrow tunnels, thin walls, detached solids and material boundaries survive coarsening within the declared minimum feature size.
- Apply brush edits directly to GPU pages; update revisions and dirty only intersecting neighbors/halos.

### Stage F — geometry and physics consumers

- Compare adaptive Dual Contouring and Surface Nets against the same source fixtures.
- Add persistent derived geometry pages and GPU culling.
- Add an SDF/gradient physics adapter or localized collision extraction.

## 11. Acceptance metrics

Measure the information pipeline, not just FPS:

- source page bytes by channel and level;
- logical pages, resident pages, pinned pages and warm pages;
- pool occupancy, fragmentation and high-water mark;
- page requests, dedup hits, queue overflow and request-to-resident latency;
- disk bytes read, CPU decode time, staging bytes and GPU copy time;
- changed pages per edit and pages re-uploaded without content changes (must be zero);
- page reuse rate after camera returns;
- evictions by reason and stale-generation/revision rejection counts;
- source approximation/normal error and topology regressions;
- GPU query/meshing time and geometry-cache reuse;
- physics-page residency and collision update latency.

A design is not accepted merely because the source is stored in a GPU buffer. It must demonstrate persistent residency, bounded uploads, correct fallback, safe eviction and feature-preserving quality changes on the target Vulkan device.

## 12. Current branch gap

The currently disabled runtime renderer is intentionally only a clear + ImGui shell. This document is a design decision, not a claim that the new pools or loader already exist.

The old implementation is not this architecture:

- TerrainWorldData uses fixed 1 m sampling, CPU-owned 16³ edit blocks and procedural base-density evaluation.
- TerrainGpuDensityStorage was a separate limited clipmap/validation subsystem, not a persistent sparse source-page cache; it is no longer constructed by the runtime renderer.
- There is no GPU page request queue, page table, persistent source page pool, staged page-streaming pipeline, retention policy or eviction manager yet.
- The old Surface Nets output and its fixed page pool are not a substitute for the source hierarchy.

The next code milestone is Stage A and Stage B: implement/validate the logical page format and persistent GPU source pool before restoring geometry rendering.
