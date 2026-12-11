# Terrain pipeline — implementation contract

**Implementation:** RimClone.Engine/Terrain + RimClone.Engine/Graphics  
**Renderer:** BRUTAL Vulkan 1.3  
**Authoritative density pitch:** 0.20 m on X/Y/Z

## 1. Source is authoritative

The world is a 4608 × 4608 m region map with a 100 m vertical range (24 × 24 regions, 192 m each; 21.23 km² total surface). Regional height pages carry the large-scale terrain form. The signed density field is evaluated at 20 cm spacing from those pages plus the procedural cave volumes.

The scalar convention is:

- density > 0: solid;
- density < 0: air;
- density = 0: boundary.

The complete 23,041 × 501 × 23,041 source lattice is not allocated as one dense tensor. Untouched density is evaluated procedurally. Imported and edited data is published through copy-on-write 16³ storage pages. Material IDs and gameplay flags remain independent channels.

The regional height page keeps macro relief compact at 1 m spacing. Its deterministic generator creates a high central alpine massif with a folded crest and three deliberately placed summits, plus a stepped mesa, a deep rimmed basin, rolling uplands and branching erosion valleys. Domain-warped noise contributes texture and local erosion, but the main mountain layout is fixed and reproducible. The highland rises to roughly 85–95 m inside the 100 m source range. Near the zero surface, the density sampler adds deterministic sub-metre relief at the 20 cm sample coordinates without allocating another height atlas.

## 2. Real 3D density and tunnels

The central massif is a solid volume with an authored internal cave layout. A lower S-shaped through-gallery runs between the mountain flanks and passes through a large lower hall; side branches end in separate chambers. Above it, a middle branching gallery crosses a broad cavern, while a third upper level forms a smaller gallery beneath the summit. Two vertical shafts connect the levels and a narrow chimney exits through the main peak. The cave network uses fixed capsule and ellipsoid SDF primitives: its topology and placement are deterministic, not random. The ridge spine is also part of the signed-density field. The Surface Nets mesher extracts the outer mountain boundary, cave walls, chamber surfaces and skylight boundary from one source field.

A fully enclosed tunnel cannot be seen from an exterior camera without opening the terrain. The active **F2 density showcase** therefore builds a true section of the source field:

- section dimensions: 128 × 100 × 25.6 m;
- centre: world origin;
- source pitch: 0.20 m;
- render tile: 32³ cells (6.4 m);
- clipping affects only the section snapshot, never the authoritative world density;
- neighbour tiles own the clip-boundary edges, so the section gets complete side caps;
- the four fixed clip walls retain the SectionCap flag; the Vulkan fragment shader gives flagged surfaces the configurable cut tint and hatch pattern.

The resulting section shows the highland summit and ridge, all three cave levels where they intersect the slice, the connecting shafts and inner cut faces that expose the interior. The F1 view remains the full-world strategic overview, sampled at 6 m mesh spacing from the 1 m height pages.

## 3. Surface extraction and packets

TerrainChunkMesher performs Surface Nets at one source cell per step. A two-sample halo supplies neighbouring cell vertices and normal context. Every grid edge has one owning tile; adjacent tiles read identical global samples.

Each CPU packet contains:

- shared positions and normals;
- indexed triangles;
- one ushort MaterialId per triangle;
- one ushort Flags bit field per triangle;
- source revision metadata;
- a geometry hash over positions, normals, indices, materials and flags.

A source revision is not part of the hash. If the effective packet is unchanged, the cache reuses the previous packet and the GPU keeps its allocation.

## 4. Density section build

The startup showcase captures immutable tile snapshots from the authoritative source. It uses a fixed number of background workers, claimed through an Interlocked index; it does not create one task per tile. Worker code only creates CPU packets.

The section clip is retained per resident tile. A later carve/paint rebuild captures the same clip, so rebuilding a dirty tile cannot accidentally replace the section mesh with an unclipped chunk.

The render thread commits completed packets and performs GPU uploads. Geometry hashes prevent unchanged mesh uploads.

## 5. Vulkan resource path

Each tile is converted into a vertex stream grouped by the exact pair (MaterialId, Flags). The groups become draw ranges in one VMA buffer for that tile. The CPU packet retains indexed geometry; triangle expansion happens only at the renderer adapter boundary.

Base-rock colour remains a shader parameter. The adapter converts the SectionCap triangle flag into a SurfaceKind vertex attribute; the fragment shader applies the configurable cut tint and world-space hatch. Camera yaw, pitch, target, distance and aspect ratio are push constants; camera motion does not rebuild or re-upload meshes. The moving section plane and cut tint are push constants shared by the vertex and fragment stages.

## 6. GPU section plane and cap mesh

The optional F2 section plane is independent of the source density clip. It keeps the positive half-space of the normalized plane equation:

`dot(normal, worldPosition) - distance >= 0`.

The UI exposes plane height, tilt and azimuth. The fragment shader discards pixels on the removed side, so dragging the plane only changes push constants. It does not resample the SDF, rebuild Surface Nets, modify CPU packets, or replace any resident tile VMA buffer. F1 overview rendering is not clipped.

A solid cap is generated only when the player requests it. The cap builder reads the immutable CPU packets already resident for F2 and intersects their existing triangles with the plane. It does not read the source SDF. Endpoints are welded in plane space, closed contours are traced, and a scanline/even-odd fill tessellates the cross-section. The even-odd rule preserves nested cave contours as holes. Incomplete or non-manifold contours are skipped rather than being filled with guessed polygons.

The cap is built on a background task and uploaded into one independent VMA vertex buffer. Its hash includes the plane and source packet geometry. Moving the plane instantly hides a cap produced for an older plane; pressing **Build / refresh cap** creates the matching cap. A source-mesh edit invalidates and releases the old cap. The main tile buffers remain resident and unchanged during all plane movement and cap generation.

## 7. Camera contract

The reusable camera implementation lives in `Camera.Core`, a standalone `net10.0` project referenced by the engine. Its public boundary is:

- `CameraInput`: movement axis, accumulated orbit/pan deltas, zoom/speed wheel steps, viewport height and auto-rotation flag;
- `CameraController`: target state, camera state, movement speed, constraints and damped update;
- `CameraState`: yaw, pitch, distance and target position;
- `CameraBindings`: serializable semantic key and mouse bindings.

The core has no GLFW, Vulkan, ImGui, terrain or window dependency. `GlfwCameraInputAdapter` is an engine-side adapter: it reads GLFW events, applies the saved bindings and emits `CameraInput`. The renderer receives `CameraState` only. A different project can reuse the same core with a Raylib, Stride or custom adapter and its own render-state conversion.

Default controls:

- Shift + RMB drag or Shift + MMB drag: orbit yaw and pitch around the current target.
- MMB drag without Shift: pan the target in the camera ground plane.
- WASD: camera-relative movement with a fixed maximum world speed (default 60 m/s), smooth acceleration, braking and damped follow.
- RMB + mouse wheel: adjust absolute camera movement speed (1–2000 m/s).
- Mouse wheel without RMB: smooth zoom changes camera distance only; the camera target stays fixed.
- Orbit, pitch, pan and zoom use frame-rate-independent critically damped smoothing.
- F1: full 4608 × 4608 m height overview at 6 m mesh spacing.
- F2: 3D density section through the central tunnel system.
- Auto-rotation is disabled by default.

Settings → Camera and controls allows press-to-rebind for movement keys (letters, digits and navigation keys), orbit/pan mouse buttons and modifiers, and the two mouse buttons used for speed adjustment. Duplicate movement keys are swapped. Escape cancels capture; E, F1 and F2 are reserved for engine actions. These bindings and the camera state are persisted in engine-settings.json.

## 8. Current limits

Implemented in the demo:

- 4608 × 4608 m regional map (24 × 24 regions) and 100 m vertical range;
- 20 cm signed density sampling in all three axes;
- deterministic three-level mountain cave network, summit chimney and sub-metre surface relief;
- sparse 16³ edit pages and immutable snapshots;
- 32³ Surface Nets tiles with shared halo samples;
- a real 3D density section that exposes internal tunnels;
- GPU half-space clipping for F2 with height, tilt and azimuth controls;
- separate cap generation from resident triangle meshes, with closed contour tracing and even-odd hole preservation;
- configurable cut-surface tint and world-space hatching;
- section-cap flags and distinct cap tint;
- bounded startup mesh workers and persistent VMA buffers;
- damped RTS-style orbit, pan and zoom camera with inertial keyboard movement;
- separate F1 height overview and F2 density-section views;
- live diagnostics for source storage, sparse edit channels, CPU mesh payload and resident GPU vertex buffers.

Still pending:

- camera-frustum streaming of arbitrary 20 cm tiles across the entire 4608 × 4608 m world (the F2 view is a focused central section, not a full-world fine mesh);
- robust cap recovery for open/non-manifold intersection contours and planes coincident with existing mesh faces;
- a true arbitrary clipping volume (slab/box) and an inverse-side toggle;
- fixed bounded worker scheduler and cancellation/backpressure for general terrain edits;
- byte-bounded CPU/GPU cache and LRU eviction;
- save/load streaming for edited region pages;
- detachable fragments and general CSG;
- automated seam/geometry/material and section-cap topology regression suite;
- swapchain resize and multi-frame synchronization;
- target-PC performance and edit-to-visible latency measurements.
