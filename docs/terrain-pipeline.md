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

## 2. One world source and its horizontal section

The central massif is a solid volume with an authored internal cave layout. A lower S-shaped through-gallery runs between the mountain flanks and passes through a large lower hall; side branches end in separate chambers. Above it, a middle branching gallery crosses a broad cavern, while a third upper level forms a smaller gallery beneath the summit. Two vertical shafts connect the levels and a narrow chimney exits through the main peak. The cave network uses fixed capsule and ellipsoid SDF primitives: its topology and placement are deterministic, not random. The ridge spine is also part of the signed-density field.

There is one `TerrainWorldData` for the entire 4608 × 4608 m map. The views do not create separate worlds or isolated demonstration volumes:

- **F1 — world surface:** the full map surface, built from the same regional height pages.
- **F2 — horizontal section:** the full map sampled at one selected world height Y. Positive density is solid; negative density remains empty. Cave tunnels appear wherever they intersect the selected height.
- **Settings → Terrain:** choose the view, set the section height and apply it. The requested slice is built in a background task. The previous GPU buffer remains valid until the replacement mesh is ready.

The horizontal builder reads the authoritative `TerrainWorldData.GetDensity` path, so sparse density edits override the procedural base and cave SDFs remain part of the section. It never creates or mutates a second density field. The selected height snaps to the source's 20 cm vertical lattice.

The 21.23 km² section is currently sampled at **6 m in X/Z** to bound whole-world geometry. This is deliberately a world-scale overview; it does not claim 20 cm horizontal detail. A 6 m grid can under-resolve narrow passages, so close-up 20 cm slice tiles and camera-driven streaming are still needed for detailed local inspection.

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

## 4. World view builds

The world surface is built once from the regional height pages. The horizontal section samples the same immutable world source at a selected Y plane. Its X/Z grid is world-aligned and covers the complete map, with a 6 m step. Each grid cell is split into two consistently wound triangles; each triangle is clipped against the positive-density half-space. This leaves polygonal solid regions and preserves negative-density voids.

The build is one background task, not one task per cell. It produces a CPU packet tagged with the source revision and snapped slice height. If the requested height or world revision no longer matches, the stale packet is discarded. A valid result is uploaded as a replacement for the dedicated horizontal-slice buffer.

The view switch itself does not rebuild the source world. Camera movement and view toggles only select which already-built world packet is drawn.

## 5. Vulkan resource path

Each world representation is converted into a vertex stream grouped by the exact pair (MaterialId, Flags). The groups become draw ranges in one VMA buffer per representation. The world surface and horizontal section have separate persistent GPU buffers and are selected by the active view. Geometry hashes prevent uploading identical geometry again.

The adapter converts the SectionCap triangle flag into a SurfaceKind vertex attribute. The fragment shader applies the configurable cut tint and world-space hatch to the horizontal section. Camera yaw, pitch, target, distance, aspect ratio, terrain tint and cut tint are push constants; camera motion and view switching do not rebuild the world source or either mesh.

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

Implemented:

- one 4608 × 4608 m world source (24 × 24 regions) and 100 m vertical range;
- 20 cm signed density sampling in all three axes;
- deterministic three-level mountain cave network, summit chimney and sub-metre surface relief;
- sparse 16³ edit pages and immutable tile snapshots;
- complete F1 world surface;
- F2 horizontal section across the complete world from the same signed density source;
- section height selection in the settings UI, snapped to the 20 cm vertical source pitch;
- 6 m world-scale X/Z sampling for the complete horizontal section;
- separate persistent VMA buffers for the world surface and horizontal section;
- world-space cut tint and hatch shader;
- damped RTS-style camera orbit, pan, zoom and inertial keyboard movement;
- diagnostics for source storage, edited channels, CPU world mesh and resident GPU geometry.

Still pending:

- camera-driven 20 cm horizontal slice tiles and local refinement when zooming in;
- camera-frustum streaming of arbitrary 20 cm 3D surface tiles over the world;
- lower-memory indexed GPU draws for large world representations;
- generic map-generation profiles (dimensions, seed, relief features and cave layouts) instead of the current authored RimClone world profile;
- fixed bounded worker scheduler and cancellation/backpressure for repeated map builds;
- byte-bounded CPU/GPU cache and LRU eviction;
- save/load streaming for edited region pages;
- detachable fragments and general CSG;
- automated seam/geometry/material and horizontal-section topology regression suite;
- swapchain resize and multi-frame synchronization;
- target-PC performance and edit-to-visible latency measurements.

