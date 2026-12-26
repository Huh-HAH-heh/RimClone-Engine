# Terrain source-data specification

Status: architecture requirements for the renderer rewrite  
Target branch: `feature/terrain-gpu-rework`  
Scope: authoritative representation of deformable 3D terrain and shape data. This document is independent of any renderer or meshing algorithm.

Related implementation design: [GPU source pages, residency and adaptive quality](terrain-gpu-page-format-and-residency.md).

## 1. Core requirement

The source data describes the actual 3D world, not a heightmap, render mesh, list of chunks, or pre-generated vertices. It must represent arbitrary volumetric solids and empty space and must be the common origin for:

- visual geometry and GPU rendering;
- deformation and material/flag editing;
- collision and physics queries;
- persistence, streaming and gameplay queries.

The same source may produce different visual and collision representations. Neither representation becomes authoritative.

The format must support caves, tunnels, cavities, overhangs, bridges, thin walls, disconnected solid pieces, arbitrary enclosed voids and multiple independent objects. A surface-only or height-only representation is insufficient.

## 2. Required source semantics

### 2.1 Volumetric implicit field

The primary geometric value is a signed scalar field sampled in world or object-local coordinates.

- The zero isosurface defines the solid boundary.
- Preserve the current project convention: positive values mean solid, negative values mean empty space.
- Values are distances in meters and should approximate signed distance near the surface. If an operation or approximation makes them non-metric, its error bound must be known; do not silently treat arbitrary density as exact distance.
- Sampling must work at arbitrary positions, not only at integer grid points.
- Gradients must be available or derivable for normals, surface orientation, ray queries and collision response.

This gives a consistent representation for arbitrary topology while allowing the mesher to create, move and remove vertices as the zero surface changes.

### 2.2 Surface attributes

Geometry is not the only source information. The field must also expose:

- material ID;
- physical/gameplay flags;
- optional material blend weights or layered attributes where a single ID is insufficient;
- stable object/source identity where gameplay needs to distinguish objects.

Attributes must survive meshing, edits, save/load and physics queries. The GPU representation must include material and flag channels; material support cannot stop at the CPU source or be reduced to a single global draw group.

### 2.3 Objects and transforms

The data model must support both one large continuous terrain volume and separate 3D field objects.

Each object/volume needs stable identity, local bounds, transform, source revision and a reference to its field data. Rigid transforms should not require rewriting all field samples. Object composition must be able to express union, subtraction, intersection and smooth blending, with material/flag rules made explicit.

The field representation must preserve disconnected solids and enclosed voids. It must not infer that everything below one top surface is solid.

## 3. Sparse adaptive storage

Use a sparse hierarchy of fixed-size 3D bricks/pages with a resolution level attached to each page. The hierarchy provides nonuniform source spacing without changing the page's memory layout.

Requirements:

- Pages are addressed in a stable global integer coordinate system plus a dyadic resolution level.
- Fine pages retain detail; coarse pages are derived approximations or explicit coarse source data with a tracked error bound.
- Parent/child precedence and page ownership are deterministic. A sample on a page boundary has one canonical owner.
- Neighboring resolution levels have a defined balance/transition rule (initial target: 2:1 balance where needed by sampling/meshing).
- Halo/ghost samples support gradients, brush kernels and meshing across page borders, but halos are not independent authoritative samples.
- Empty and uniform regions are represented compactly without allocating full dense volumes.
- Page dimensions and channel packing are selected from measured GPU access/coalescing and memory behavior, not inherited blindly from the old render tile size.

The source hierarchy is not the render LOD. Screen-space LOD may select which representation to display, but must never erase or overwrite the finest source detail.

## 4. GPU residency and processing

The runtime must have a persistent GPU-resident working set for source pages and their attributes.

- GPU page tables map logical source coordinates/levels to physical page slots.
- Source values, materials and flags are available to compute without a CPU sampling loop or a per-frame upload.
- Deformation kernels update only affected pages and required neighborhoods.
- Geometry extraction, topology/count allocation, vertex/index generation, normals, attribute propagation, hierarchy queries and visibility work can consume GPU-resident source data directly.
- GPU-to-GPU stages are ordered with explicit Vulkan memory dependencies.
- No per-frame readback of source samples, vertices, indices, visibility lists or generated mesh metadata is allowed.
- CPU is permitted for file I/O, streaming decisions, input, compact edit-command submission, resource lifetime and explicit infrequent diagnostics/picking. It must not walk every voxel/page/vertex each frame.
- The entire world does not have to fit in VRAM. Use sparse residency: active/hot pages live in device-local memory; cold pages are serialized/compressed and streamed through bounded staging. Eviction must respect the last GPU-use fence/timeline value.
- Re-upload only changed or newly resident pages. An unchanged source page must not be copied again merely because the camera moved.

The GPU working set is persistent across frames. It must not be rebuilt as a transient clipmap every frame.

## 5. Deformation model

Edits are source operations, not mesh displacement.

Required operation families:

- add/raise and subtract/carve;
- fill and smooth;
- flatten/plane projection;
- paint/material replacement and flag modification;
- object-level union/subtract/intersection and transforms;
- future support for custom field operators.

An edit is a compact, ordered, revision-tagged command with operation parameters and affected bounds. GPU execution must be deterministic for a given source revision and command order.

A committed edit must:

1. update authoritative field pages;
2. invalidate only intersecting source pages plus the required kernel/mesher halo;
3. mark dependent derived geometry and physics data dirty;
4. allow the new topology to add and remove vertices/triangles, not only move existing vertices;
5. preserve unaffected page data, geometry and GPU allocations.

Use a persistent edit journal or equivalent transactional mechanism so save/load and streamed pages reproduce the same result. A stale asynchronous result must never overwrite a newer source revision.

## 6. Geometry extraction contract

The mesher consumes the source field and attributes and outputs a derived surface representation.

- It must support closed and open surfaces, caves, tunnels, overhangs, disconnected components and interior cavities.
- Output vertices, indices, normals, material IDs and flags are generated from the field.
- Vertex/index counts are variable. Use bounded GPU allocation/counting (for example classify/count, prefix sum, then generate) and explicit overflow reporting/retry or page splitting.
- Rebuild only dirty pages and their necessary neighborhood. Unchanged geometry remains in persistent GPU memory.
- A page boundary must not create cracks, duplicate faces, T-junction holes or mismatched normals/materials.
- Variable source resolution requires explicit transition geometry or a proven equivalent scheme.
- Rendering LOD may simplify the derived surface but cannot mutate the source or be used as the physics truth.

Surface Nets, Dual Contouring or another isosurface extractor are implementation choices, not part of the source format. Select the first implementation by correctness on the acceptance cases, then profile it on the target GPU. Do not couple source storage to the currently disabled renderer.

## 7. Physics integration contract

The source model must be usable by a physics adapter without depending on the rendering mesh.

Preferred query surface:

- sample signed distance at a position;
- sample gradient/normal;
- query material and collision flags;
- query object identity and source revision;
- query conservative bounds and dirty-region revisions.

A physics engine that supports custom SDF/implicit shapes may query the field directly. Otherwise, generate a separate collision mesh or convex decomposition at a physics-appropriate resolution. Collision geometry has its own cache, update cadence and accuracy budget; it is not the visual LOD mesh and must not force a CPU round-trip every frame.

A deformation marks affected colliders dirty. Collision updates must be revision-tagged and must not publish stale geometry over a newer edit. Physics integration must remain optional: the source data can exist and deform before a 3D physics engine is selected.

## 8. Persistence and streaming

The save format stores source data, not GPU handles.

It must contain:

- format/schema version;
- world and object metadata/transforms;
- sparse hierarchy/page coordinates and resolution levels;
- compressed field and attribute payloads;
- page/source revisions and error bounds;
- edit journal or a compacted equivalent;
- checksums and enough metadata to validate page completeness.

Loading must reproduce the same source field independently of GPU hardware. GPU buffers, descriptors, page-table physical slots and render meshes are rebuilt caches, never serialized as authoritative state.

## 9. Correctness and performance acceptance

A source-data implementation is not accepted until tests cover:

1. sphere, box and arbitrary closed 3D volumes;
2. tunnel through a solid, enclosed cave and branching cavity;
3. overhang, bridge, thin wall and disconnected solid island;
4. union, subtraction, fill, smooth and material/flag edits;
5. brush deformation that creates and removes surface components and therefore vertices/triangles;
6. edits crossing all six page faces, edges and corners;
7. mixed-resolution neighboring pages with no field discontinuity or surface cracks;
8. stable material/flag identity through deformation, meshing and save/load;
9. deterministic save/load and edit-journal replay;
10. GPU source updates and meshing without per-frame CPU readback;
11. no GPU re-upload or geometry rebuild for unchanged pages;
12. stale worker/GPU results rejected by revision;
13. collision queries or collision-mesh rebuilds derived from the same source revision, without depending on visual LOD.

Measure GPU residency, bytes uploaded per edit, bytes read back, dirty-page count, geometry counts, update latency, memory high-water marks and frame-time impact. A design is not accepted solely because the field is stored in a GPU image; repeated work must actually execute on GPU.

## 10. Explicit non-goals / prohibited shortcuts

- Do not make a triangle mesh the authoritative world representation.
- Do not fall back to a heightmap or 2.5D surface model.
- Do not bind source resolution to camera distance or render chunk size.
- Do not rebuild/upload unchanged pages on camera movement.
- Do not read back full geometry or source volumes to CPU to finish a GPU stage.
- Do not make physics consume the renderer's visual mesh as its only collision representation.
- Do not add distant LOD rings before mixed-resolution boundaries are proven correct.
- Do not select a physics engine as a prerequisite for defining the source data.
- Do not replace the current implementation until the new source representation passes the topology, edit, boundary and persistence tests above.

## 11. Current implementation gap

The current branch has a useful prototype but does not yet satisfy this contract:

- `TerrainWorldData` is primarily CPU-owned and uses a fixed 1 m sample spacing.
- Edited payload is sparse, but stored in fixed 16³ blocks and backed by CPU-side containers.
- The default field is procedural and edited blocks override it; this is not yet a general object/field composition format.
- GPU density storage is a separate limited working volume/clipmap, not a persistent GPU-resident copy of the complete sparse source hierarchy.
- GPU density/vertex attributes do not yet provide complete per-sample material/flag propagation.
- GPU page/mesh allocation and 2:1 transitions are not a complete arbitrary-resolution source-to-surface pipeline.
- There is no physics adapter contract wired to a 3D physics engine.

These are gaps to solve in the source-data layer and its GPU residency model, not reasons to restore the previous renderer.
