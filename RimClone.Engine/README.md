# RimClone Engine

C# / .NET 10 terrain and world-engine prototype built on BRUTAL, Vulkan 1.3, VMA and Dear ImGui.

The terrain is a development foundation for a game, not a finished general-purpose engine. The current implementation prioritizes one editable 3D world field, camera-driven geometry, bounded asynchronous work and incremental GPU replacement.

## Authoritative world field

The world is one `TerrainWorldData` covering 4,608 × 4,608 × 100 metres. Its current source sample spacing is **1 metre** on X/Y/Z, giving a logical lattice of 4,609 × 101 × 4,609 samples (about 2.15 billion possible values). The field is sparse; it is never allocated as one dense array.

All density queries resolve through the same global SDF:

`TerrainWorldData.GetDensity(x, y, z)`

Unedited samples come from the deterministic procedural source (`TerrainDensitySource`, `TerrainLandform`, `TerrainNoise`, `TerrainCaveField`). Edited samples override the base field in sparse 16³ storage pages. Density is quantized to 1/256 metre in signed 16-bit values. MaterialId and Flags are channels at the same global sample coordinates.

The default world contains rolling relief, valleys, ridges, cliffs, a caldera, a mesa, a basin and authored cave volumes: galleries, chambers, shafts and a summit chimney. These are all represented by the same density field, not separate cave or heightmap systems.

The logical source resolution is currently 1 metre. The LOD hierarchy derives 2, 4 and 8 metre samples for coarser render patches. **Sub-metre authoritative edit storage is not implemented yet.** Do not describe the current system as a 20 cm terrain.

## Active rendering pipeline

1. A full-world octree selector chooses 1/2/4/8 m geometry using projected error, feature constraints and hysteresis.
2. Neighbouring leaves are balanced to 2:1. Coarse/fine faces use Transvoxel transition cells.
3. Immutable source snapshots are captured under a per-frame budget and passed to a bounded worker pool.
4. Workers build the surface and run BRUTAL's native MeshOptimizer pipeline: Vertex Cache, Overdraw and Vertex Fetch. The resulting packed CPU buffers travel with the mesh packet.
5. The render thread creates replacement VMA buffers and publishes them after the previous frame fence. Old buffers are retired after their last use.
6. Geometry hashes suppress replacement when the physical surface has not changed. GPU indices are 16-bit where the vertex count permits it.

The transient brush-preview path uses the same mesh data layout but skips Overdraw optimization because preview geometry is short-lived. Committed geometry receives the full optimization path.

The renderer includes directional and ambient lighting, procedural sky/sun, atmospheric haze, material IDs, a horizontal section view and a triangle-wireframe diagnostic. Planet curvature is applied in the vertex shader using the region radius.

## Dynamic editing

F4 or the **Редактор** button opens the terrain editor. Available operations are raise, lower, carve, fill, smooth, flatten and material paint. A held brush emits strokes at 30 Hz.

Edits are applied to a copy-on-write world fork on a background task. The changed sample bounds invalidate only intersecting LOD nodes and their mesher halo; unaffected source pages, mesh packets and VMA buffers remain reusable.

For immediate feedback, the renderer builds temporary deformation previews from the active draw list on a background task. Completed batches are versioned against brush edits, active draw-list coverage and resident base-mesh replacements; each packet also checks its base reference and expected visual hash before upload. At most eight preview buffer replacements are uploaded per frame. The previous mesh remains visible until its replacement is ready.

The preview is deliberately not the authoritative geometry. In particular, a temporary carve/fill preview can move existing vertices but cannot create a new cave opening or tunnel topology. The committed SDF rebuild supplies the actual topology asynchronously.

## Current limitations

- Finest authoritative density/edit spacing is 1 m; sub-metre local refinement is a future source-storage capability.
- Adaptive source hierarchy and adaptive meshing prototypes exist, but the camera worker production path still uses the tested Transvoxel mesher.
- Terrain materials currently use material IDs and procedural shader tinting rather than a complete PBR texture/biome authoring system.
- Edited source pages are currently in memory; persistent world save/load is not implemented.
- The terrain regression program contains source, seam, LOD, editing and mesh-optimization checks. It still needs a Release build and runtime profiling on the target PC, especially during continuous digging and fill operations.

## Diagnostics and tests

Each launch writes subsystem logs to `RimClone.Engine/logs/<UTC timestamp>/`, including editor, raycast, world, meshing, GPU and engine logs. The GPU log includes upload skips, replacement counts, buffer bytes, and fence timing. Meshing logs include selector, snapshot, worker and packet timing.

Open `RimClone-Engine.sln` from the repository root.

From PowerShell:

~~~powershell
dotnet restore .\RimClone-Engine.sln
dotnet build .\RimClone-Engine.sln -c Release
dotnet run --project .\RimClone.Engine.Terrain.Tests\RimClone.Engine.Terrain.Tests.csproj -c Release
dotnet run --project .\RimClone.Engine\RimClone.Engine.csproj -c Release
~~~

## Camera

The camera controller is a separate `Camera.Core` project with no GLFW, Vulkan, ImGui or terrain dependency. The engine translates device input into semantic camera input.

- Shift + RMB or Shift + MMB drag — orbit.
- MMB drag — pan.
- WASD — camera-relative movement with acceleration, braking and inertia.
- RMB + mouse wheel — adjust movement speed.
- Mouse wheel — zoom.
- F1 — full world surface; F2 — shader-clipped view; F3 — section panel; F4 — terrain editor.
