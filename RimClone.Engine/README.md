# RimClone Engine

Standalone C# engine prototype built on the BRUTAL framework. The application currently runs a small editable volumetric terrain scene through a custom Vulkan renderer.

## Terrain

- Source spacing: **0.20 m on X/Y/Z**.
- Positive signed density is solid, negative is air, zero is the extracted boundary.
- Unmodified terrain is sampled from the base field; changed samples live in sparse 16³ storage blocks.
- Storage block channels use contiguous BRUTAL native lists and copy-on-write updates.
- Render tiles contain **32 × 32 × 32** cells and read a two-sample halo.
- A render tile snapshots only the storage blocks it intersects. Workers do not access the mutable world index.
- Only loaded render tiles are rebuilt after edits. Unloaded tiles are built when requested.
- Surface packets contain shared positions/normals/indices plus per-triangle 16-bit material IDs and flags.
- An unchanged geometry hash keeps its GPU allocation.
- Vulkan allocation, upload and draw submission stay on the render thread.

More detail: [terrain storage](../docs/terrain-storage.md).

## Controls

- **Menu** or **ESC** — open/close the menu.
- **Continue** — return to the terrain.
- **Settings** — open camera and terrain controls.
- **RMB + drag** — rotate.
- **Mouse wheel** — zoom.
- **E** — carve.

## Run

From the repository root:

~~~powershell
dotnet run --project .\RimClone.Engine\RimClone.Engine.csproj -c Release
~~~

## Current gaps

- loading the original 2304 × 2304 m RimClone world data;
- save/load for procedural parameters and sparse edits;
- general CSG brushes, mesh-to-field conversion and detached fragments;
- bounded worker queue and CPU/GPU memory budgets;
- camera-frustum tile streaming and cache eviction;
- shader cutaway, section caps and fog-of-war;
- resize-safe Vulkan swapchain recreation;
- automated geometry/seam tests and target-GPU performance measurements.
