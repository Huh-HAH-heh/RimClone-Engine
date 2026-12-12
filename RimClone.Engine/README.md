# RimClone Engine

C# terrain prototype built on BRUTAL, Dear ImGui and Vulkan.

## One world field

The world is one `TerrainWorldData` covering 4608 × 4608 × 100 m. Its logical density pitch is 0.20 m on X/Y/Z.

There is no regional heightmap, no `TerrainWorldRegion`, and no second terrain data owner. Every terrain query resolves through one global scalar field:

`TerrainWorldData.GetDensity(x, y, z)`

The default value is evaluated by `TerrainDensitySource.GetDensity`. Its pure helper functions (`TerrainLandform`, `TerrainNoise`, `TerrainCaveField`) compose one signed-density result: rolling landform, mountain massif, erosion, ridge, escarpment and authored air volumes. They contain no arrays, pages, mutable map state or independent geometry.

Edited/imported samples override the default value in one global dictionary keyed by `TerrainStorageCoord(X, Y, Z)`. Sparse 16³ blocks are storage pages only, not regions or separate worlds. Density, MaterialId and Flags are channels on those same global sample addresses. `GetDensity`, `GetMaterialId` and `GetFlags` always resolve the same world coordinate.

The logical lattice has 23,041 × 501 × 23,041 samples (265,974,728,181 values). It is not allocated densely. Unallocated samples come from the single default density function; explicit sparse blocks override those samples through the same world API.

The default landform includes rolling uplands and erosion valleys, a central alpine massif with a folded multi-summit crest, a broken ridge belt, a volcanic caldera, a stepped mesa and a rimmed basin. The massif also contains a deterministic cave system: a lower through-gallery, side chambers, a middle branching gallery, upper chambers, connecting shafts and a summit chimney. Solid and air volumes all contribute to the same scalar field.

## One surface, two views

`TerrainWorldSurfaceBuilder` derives one full-world packet wherever solid meets air. It includes the outside terrain and every sampled cave wall, overhang and cliff. The far-world overview uses a 6 m Surface Nets pitch. When the camera comes within 120 m or the editor is armed, a 3 × 3 × up to 3 tile volume of 32³-cell render tiles is built asynchronously at the source 20 cm pitch on all three axes. The vertical window follows the camera target or brush contact. The overview is clipped only inside the exact 3D volume covered by the complete local window; terrain above and below it remains visible from the overview.

F1 and F2 draw the exact same CPU packet and resident Vulkan vertex buffer:

- **F1 — full surface:** fragment clipping is disabled.
- **F2 — horizontal section:** the fragment shader discards fragments below the selected world Y.
- **F3 — section panel:** opens a floating panel with an immediate height slider.

Changing section height updates one push constant only. It does not start a terrain build, recalculate a packet, hash geometry, allocate a VMA buffer or upload a replacement mesh. There is no separate cut-cap mesh and no Apply/Rebuild button. The view simply reveals the pre-existing solid/air boundaries above the chosen height.

## Derived render data

Render tiles, tile snapshots, Surface Nets packets and GPU buffers are derived caches. They do not define the terrain or supply an alternative height source. They read the same `TerrainWorldData.GetDensity`, `GetMaterialId` and `GetFlags` interfaces.

Settings → Performance shows logical X/Y/Z dimensions, theoretical dense-memory equivalents, actual sparse block/channel counts, CPU packet memory and resident GPU vertex bytes. The HUD identifies whether the renderer is using the 6 m overview or the 0.20 m local tile window. In Settings → Terrain, “Показывать треугольную сетку” overlays every triangle edge: orange-red edges are hidden by depth, cyan edges are depth-visible. Edge buffers are generated lazily and cached with each GPU mesh. Payload figures exclude managed dictionary and allocator metadata.

## Terrain editing

F4 or the **Редактор** button opens a separate collapsible window. Enable the brush, choose a tool, set its radius and strength, then hold LMB over the terrain.

The polymorphic `ITerrainBrush` tools are raise, lower, carve, fill, smooth, flatten and material paint. A short LMB click applies one stroke immediately; holding LMB continues at 30 Hz. A click made while detail tiles are building is queued for up to 15 seconds. The ray picker uses the inverse of the current camera projection and trilinearly samples the same 3D SDF. Density edits update sparse blocks in one batched revision; material paint updates the MaterialId channel. The edited sample bounds invalidate only intersecting local render tiles. If a tile build becomes stale during a stroke, its completed packet is shown as a temporary preview and immediately queued for the newest revision. Unaffected tiles and GPU buffers are preserved.

The editor's **Маркеры последних изменений** checkbox toggles a derived overlay with the last 12 successful changes: orange brush-radius rings, yellow center pins and cyan boxes around exact changed sample bounds. Marker geometry is not part of the authoritative SDF or save data; GPU refresh during a continuous drag is throttled to 4 Hz.

The local high-resolution footprint is 3 × 3 × up to 3 tile layers around the active Y coordinate, at most 27 tiles rather than the former full-height 144-tile stack. Releasing LMB no longer starts a full-world overview rebuild while the cursor remains in the same detail window; the overview is refreshed asynchronously only when that window moves or is evicted. Edits currently live in memory; world save/load serialization is not yet implemented.

Each launch writes subsystem diagnostics to `RimClone.Engine/logs/<UTC timestamp>/`: `terrain-editor.log`, `terrain-raycast.log`, `terrain-world.log`, `terrain-meshing.log`, `terrain-gpu.log`, `camera-input.log` and `engine.log`. The files record brush strokes, ray vectors, SDF costs, stale tile generations, mesh timings, GPU uploads/fence waits and MMB camera pan vectors.

## Camera

The camera controller is a separate project reference: `Camera.Core`. It contains no GLFW, Vulkan, ImGui or terrain dependency. It consumes semantic `CameraInput` and exposes `CameraState`; the engine-specific GLFW adapter translates device events and configured bindings.

Default controls:

- Shift + RMB drag or Shift + MMB drag — orbit.
- MMB drag without Shift — pan.
- WASD — camera-relative movement with acceleration, braking and inertia.
- RMB + mouse wheel — adjust absolute WASD movement speed.
- Mouse wheel without RMB — zoom.
- F1 — full world surface; F2 — shader-clipped view; F3 — section panel; F4 — terrain editor.
- Auto-rotation is disabled by default.

## Open and build

Open `RimClone-Engine.sln` from the repository root in Visual Studio.

From PowerShell at the repository root:

~~~powershell
dotnet restore .\RimClone-Engine.sln
dotnet build .\RimClone-Engine.sln -c Release
dotnet run --project .\RimClone.Engine\RimClone.Engine.csproj -c Release
~~~
