# Terrain pipeline — implementation contract

**Implementation:** `RimClone.Engine/Terrain` + `RimClone.Engine/Graphics`  
**Renderer:** BRUTAL Vulkan 1.3  
**Logical source pitch:** 1.00 m on X/Y/Z  
**Far-world overview pitch:** inactive / not used by the current renderer  
**Near-camera tile pitch:** 1.00 m
**World up axis:** +Y

## 1. One authoritative world field

There is exactly one world: `TerrainWorldData`. Its scalar field is queried in global X/Y/Z coordinates:

- density > 0: solid;
- density < 0: air;
- density = 0: solid/air boundary.

There is no regional heightmap, no per-region surface-height array and no second terrain generator. `TerrainDensitySource.GetDensity(x,y,z)` evaluates the deterministic default 3D field. The rolling landform term, mountain, mesa, basin, escarpment, caves and shafts are combined inside that same density function.

The field's explicit data is stored in one sparse dictionary keyed by global `TerrainStorageCoord(X,Y,Z)`. A 16³ block is only a storage page for samples that have been imported or edited; it is not a separate region or world. `TerrainWorldData.GetDensity` resolves an explicit sample when its block exists and otherwise evaluates the same default scalar field. Materials and gameplay flags are channels attached to those same global sample addresses.

The full 4,609 × 101 × 4,609 lattice is not allocated densely. At a 1.00 m pitch it represents 2,145,530,981 logical samples; a dense short array would require roughly 4.0 GiB. Sparse pages and procedural evaluation avoid allocating that volume up front.

## 2. Geometry is derived, never authoritative

`TerrainWorldSurfaceBuilder` reads the single field and extracts the boundary wherever solid meets air. That includes the exterior surface, vertical cliffs, overhangs, cave walls, chambers and openings. Render packets are derived caches; they do not own or redefine terrain data.

The active renderer has no separate far-world overview. Render tiles are split horizontally into 8 × 8 m X/Z columns and vertically into 8 m Y layers. `TerrainWorldScene` scans the full X/Z extent of the 4,608 × 4,608 m world; camera distance and target never restrict terrain residency or remove tiles. For worlds up to 64 layers, each column's vertical bitmask visits only potentially occupied surface/cave layers via trailing-zero enumeration instead of scanning every Y layer. Cave selection first rejects shapes by their horizontal bounds, builds a conservative candidate Y mask from intersecting capsules/ellipsoids, then runs the exact 3D intersection only for those candidate layers. Worlds taller than 64 layers retain a full-Y fallback because the current column mask is 64-bit. Camera frustum and distance affect initial build priority only: tiles outside the view are still scheduled, retained and submitted. Vulkan draw submission does not frustum-cull resident terrain tiles. Tile snapshots are captured and meshed in bounded batches; each completed tile is published independently. Source samples remain on the same global 1 m lattice in every tile.

## 3. Horizontal section is clipping, not geometry generation

F1 and F2 draw the same world mesh and use the same GPU buffer:

- **F1:** fragment clipping disabled;
- **F2:** fragments above the chosen world Y are discarded; the volume at and below the plane remains visible.

The section slider changes only the height push constant. It does not start a terrain build, allocate a CPU packet, compute a geometry hash, create a VMA buffer or upload a replacement mesh. No horizontal cap mesh is generated. The view exposes the pre-existing surfaces that border air inside the remaining lower volume.

F3 opens the floating section panel. The slider applies immediately; there is no Apply/Rebuild action. The camera may follow the selected height, but the mesh remains unchanged.

## 4. Surface packets and GPU residency

A packet contains positions, normals, triangle indices, per-triangle MaterialId and flags, source revision and a geometry hash. The GPU adapter converts the packet into one vertex stream grouped by material/flags. The renderer owns persistent VMA buffers and keeps unchanged geometry resident.

The fragment shader receives the clipping-enabled flag and section Y through push constants. No surface-kind channel is needed: exterior, overhang and cave triangles all use the same path.

The optional **triangle wireframe** debug mode uses a cached line-list buffer derived from each packet's triangle indices. It draws all edges in orange-red with depth testing disabled, then redraws depth-visible edges in cyan with depth testing enabled. This exposes occluded triangles without relying on Vulkan's optional non-solid polygon mode. Edge buffers are created only when the setting is first enabled and are retained with the corresponding GPU chunk; toggling the mode does not rebuild or re-upload the surface mesh.

## 5. Storage and edits

- Global sample pitch: 1.00 m.
- Sparse storage page: 16³ samples (16 m).
- Render-tile mesher: 8³ cells with a two-sample halo.
- Density: signed short quantized at 256 units per density metre.
- MaterialId: ushort.
- Flags: ushort.

Edits clone only affected sparse pages and publish them under their global 3D key. The world revision changes once per completed edit batch. Tile snapshots copy references to the intersecting immutable pages and use the same default density function for untouched samples.

## 6. Current limits

Implemented:
- one global 1 m source lattice and one X/Y/Z sparse block directory;
- adaptive hierarchy and adaptive surface extraction from the same source;
- 8 × 8 × 8-cell render tiles across X, Y and Z;
- full-world terrain residency; camera frustum and distance affect build priority only, never tile inclusion or draw submission;
- cave Y candidates pruned by horizontal capsule/ellipsoid bounds before exact 3D tests;
- per-tile completion queue with bounded per-frame publication;
- capsule/ellipsoid cave candidate tests and sparse edit occupancy;
- persistent Vulkan buffers with geometry-hash upload suppression.

Still pending:
- local .NET build and regression-harness execution;
- full watertight/manifold validation of mixed-size adaptive seams;
- target-PC timings for source evaluations, hierarchy build, triangles, CPU packets and GPU uploads;
- save/load streaming for global sparse edit pages;
- edit-to-visible latency measurements under continuous brush strokes.

`TerrainWorldSurfaceBuilder` remains old code, but `BuildInitial()` returns no overview packet and the active scene does not use a separate overview mesh.

## 7. Camera contract

The reusable camera implementation lives in `Camera.Core`, a standalone `net10.0` project referenced by the engine. The core has no GLFW, Vulkan, ImGui, terrain or window dependency. `GlfwCameraInputAdapter` translates platform events into camera input; the renderer receives only camera state. World Y is up: positive pitch places the orbit camera above its target, the Vulkan projection flips view Y for the positive-height viewport, and the terrain raycaster uses the inverse transform.

F1 toggles the full world view, F2 enables the horizontal shader clip, and F3 opens or hides the section-height panel. The section slider does not rebuild geometry.
