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

## Rendering architecture: current prototype and target

The authoritative source is one global 3D SDF with a finest supported pitch of 0.20 m. The current renderer is transitional: `TerrainWorldSurfaceBuilder` creates a separate 6 m overview mesh, while `TerrainChunkMesher` creates local uniform 0.20 m tiles. Both query the same field, but their different sampling pitches can produce different geometry and seams.

The target is **one feature-aware adaptive 3D hierarchy and one coherent surface**. The algorithm chooses local resolution from both projected screen-space error and source complexity/topology. Smooth homogeneous areas stay compact; visible cliffs, ridges, caves, tunnels, overhangs and small features are refined to the size they require. Camera distance alone never removes a source feature. Coarse hierarchy nodes must use conservative density/feature bounds; equal-sign corners are not enough to declare a volume empty because caves and detached solids may exist inside it.

The 0.20 m pitch is the current finest source/edit resolution, not a rule to sample the entire world uniformly. The hierarchy is a cache/index over `TerrainWorldData`, never a second authority. Adaptive surface extraction must stitch unequal neighbouring cells without holes or T-junctions. This architecture is documented in [`docs/terrain-rendering-architecture.md`](../docs/terrain-rendering-architecture.md); it is the target design and has not yet been implemented.

The concrete mapping from OpenVDB, AMR, screen-space error, Dual Contouring and GigaVoxels concepts to the current C# classes is documented in [`docs/terrain-technology-integration.md`](../docs/terrain-technology-integration.md). It includes implementation stages, topology-safety rules and validation gates.

The first CPU-only source hierarchy/classifier and its bounded validation harness are documented in [docs/terrain-adaptive-hierarchy.md](../docs/terrain-adaptive-hierarchy.md). This prototype is not wired into rendering yet; it currently prunes only volumes whose sign is proven by global field bounds and keeps caves, edits and unbounded landform regions for refinement.

## Derived render data

Render tiles, tile snapshots, Surface Nets packets and GPU buffers are derived caches. They do not define the terrain or supply an alternative height source. They read the same `TerrainWorldData.GetDensity`, `GetMaterialId` and `GetFlags` interfaces.

Settings → Performance shows logical X/Y/Z dimensions, theoretical dense-memory equivalents, actual sparse block/channel counts, CPU packet memory and resident GPU vertex bytes. The HUD currently identifies whether the prototype is using the 6 m overview or the 0.20 m local tile window; this is transitional behaviour to be removed during the adaptive hierarchy migration. In Settings → Terrain, “Показывать треугольную сетку” overlays every triangle edge: orange-red edges are hidden by depth, cyan edges are depth-visible. Edge buffers are generated lazily and cached with each GPU mesh. Payload figures exclude managed dictionary and allocator metadata.

## Terrain editing

F4 or the **Редактор** button opens a separate collapsible window. Enable the brush, choose a tool, set its radius and strength, then hold LMB over the terrain.

The polymorphic `ITerrainBrush` tools are raise, lower, carve, fill, smooth, flatten and material paint. A short LMB click applies one stroke immediately; holding LMB continues at 30 Hz. A click made while detail tiles are building is queued for up to 15 seconds. The ray picker uses the inverse of the current camera projection and trilinearly samples the same 3D SDF. Density edits update sparse blocks in one batched revision; material paint updates the MaterialId channel. The edited sample bounds invalidate only intersecting local render tiles. If a tile build becomes stale during a stroke, its completed packet is shown as a temporary preview and immediately queued for the newest revision. Unaffected tiles and GPU buffers are preserved.

The editor's **Маркеры последних изменений** checkbox toggles a derived overlay with the last 12 successful changes: orange brush-radius rings, yellow center pins and cyan boxes around exact changed sample bounds. Marker geometry is not part of the authoritative SDF or save data; GPU refresh during a continuous drag is throttled to 4 Hz.

The current prototype limits 0.20 m detail builds to a 3 × 3 × up to 3 tile window around the active Y coordinate, while the rest of the world uses the 6 m overview. This is not the final design: the feature-aware adaptive hierarchy will replace this two-path footprint. Edits currently live in memory; world save/load serialization is not yet implemented.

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
dotnet run --project .\RimClone.Engine.Terrain.Tests\RimClone.Engine.Terrain.Tests.csproj -c Release
dotnet run --project .\RimClone.Engine\RimClone.Engine.csproj -c Release
~~~
