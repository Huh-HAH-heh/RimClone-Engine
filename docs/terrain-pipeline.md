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

The regional height page keeps macro relief compact at 1 m spacing. Its deterministic generator creates a high central alpine massif with a folded crest and three summits, a broken northern ridge belt, a volcanic caldera, a stepped mesa, a rimmed basin, rolling uplands and branching erosion valleys. Domain-warped multi-scale noise adds fractured ridges, floodplain erosion and local relief while the large landforms remain fixed and reproducible. The highland rises to roughly 85–95 m inside the 100 m source range. Near the zero surface, the density sampler adds deterministic sub-metre relief at the 20 cm sample coordinates without allocating another height atlas.

## 2. One world source and its horizontal section

The central massif is a solid volume with an authored internal cave layout. A lower S-shaped through-gallery runs between the mountain flanks and passes through a large lower hall; side branches end in separate chambers. Above it, a middle branching gallery crosses a broad cavern, while a third upper level forms a smaller gallery beneath the summit. Two vertical shafts connect the levels and a narrow chimney exits through the main peak. The cave network uses fixed capsule and ellipsoid SDF primitives: its topology and placement are deterministic, not random. The ridge spine is also part of the signed-density field.

There is one `TerrainWorldData` for the entire 4608 × 4608 m map. The views do not create separate worlds or isolated demonstration volumes:

- **F1 — world surface:** the full map surface, built from the same regional height pages.
- **F2 — horizontal section:** a combined view containing the horizontal cut cap at the chosen Y and the SDF boundary of the terrain volume above that plane. The upper mesh includes exterior relief, cliffs and cave walls that survive the coarse sampling; the cut cap shows solid material at the exact section height.
- **F3 — floating section panel:** a dedicated height slider and Apply button, plus build status and triangle counts. The panel can also be opened from the in-view “Сечение” control. It edits the same world view, not a separate map.

The horizontal builder reads the authoritative `TerrainWorldData.GetDensity` path, so sparse density edits override the procedural base and cave SDFs remain part of the section. It never creates or mutates a second density field. The selected height snaps to the source's 20 cm vertical lattice.

The 21.23 km² cut cap is sampled at **6 m in X/Z**. The upper 3D volume is extracted with Surface Nets on a **12 m coarse grid** beginning at the selected plane. Both builders sample the same authoritative density source and tag their packets with the source revision. These are world-scale overview meshes, not 20 cm close-up geometry: narrow cave passages can be lost in the 12 m upper mesh and details narrower than 6 m can be under-resolved in the cut cap. Close-up 20 cm section tiles and camera-driven refinement are still required for detailed inspection.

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

The combined build is one background task. It produces two CPU packets: the horizontal cut cap and the upper SDF boundary. The upper builder samples a coarse 12 m X/Y/Z lattice and performs Surface Nets extraction; the cut-cap builder samples X/Z at 6 m and clips triangles against positive density at the snapped 20 cm Y level. Both packets carry the same source revision. If the requested height or world revision no longer matches, the whole result is discarded. Valid packets replace their dedicated persistent GPU buffers only after completion.

The view switch itself does not rebuild the source world. Camera movement and view toggles only select which already-built world packet is drawn.

## 5. Vulkan resource path

Each world representation is converted into a vertex stream grouped by the exact pair (MaterialId, Flags). The groups become draw ranges in one VMA buffer per representation. The world surface, horizontal cut cap and upper SDF boundary have separate persistent GPU buffers. F1 draws the world surface; F2 draws both section packets. Geometry hashes prevent uploading identical geometry again.

The adapter converts HorizontalSection and AboveSection packet flags into distinct SurfaceKind values. The fragment shader applies the configurable cut tint and world-space hatch only to the cap; upper geometry keeps the normal terrain lighting. Camera yaw, pitch, target, distance, aspect ratio, terrain tint and cut tint are push constants; camera motion and view switching do not rebuild the world source or either mesh.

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
- F2: 3D horizontal section, with the cut cap and upper SDF boundary.
- F3: open or hide the floating section-height panel.
- Auto-rotation is disabled by default.

Settings → Camera and controls allows press-to-rebind for movement keys (letters, digits and navigation keys), orbit/pan mouse buttons and modifiers, and the two mouse buttons used for speed adjustment. Duplicate movement keys are swapped. Escape cancels capture; F1 and F2 switch the world views. These bindings and the camera state are persisted in engine-settings.json.

## 8. Current limits

Implemented:

- one 4608 × 4608 m world source (24 × 24 regions) and 100 m vertical range;
- 20 cm signed density sampling in all three axes;
- deterministic three-level mountain cave network, summit chimney and sub-metre surface relief;
- sparse 16³ edit pages and immutable tile snapshots;
- complete F1 world surface;
- F2 3D section made from the horizontal density cap plus the upper SDF boundary;
- F3 floating section panel with a height slider and explicit rebuild action;
- section height snapped to the 20 cm vertical source pitch;
- 6 m world-scale X/Z sampling for the cut cap and 12 m Surface Nets sampling for the upper volume;
- separate persistent VMA buffers for world surface, cut cap and upper volume;
- world-space cut tint and hatch shader;
- damped RTS-style camera orbit, pan, zoom and inertial keyboard movement;
- diagnostics for source storage, edited channels, CPU world mesh and resident GPU geometry.

Still pending:

- camera-driven 20 cm horizontal slice tiles and local refinement when zooming in;
- higher-resolution upper-volume meshing for close inspection of narrow caves and fine SDF features;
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

