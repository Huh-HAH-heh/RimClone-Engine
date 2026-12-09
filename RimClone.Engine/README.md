# RimClone Engine

Standalone C# engine prototype built on the BRUTAL framework. The application currently runs a small editable volumetric terrain scene through a custom Vulkan renderer.

## Terrain

- Source spacing: **0.20 m on X/Y/Z**.
- Positive signed density is solid, negative is air, zero is the extracted boundary.
- Untouched base terrain is calculated procedurally; no world-sized dense 3D sample array is allocated.
- Local overrides are stored in copy-on-write **16 × 16 × 16** edit bricks.
- Surface Nets builds the boundary at the native source spacing. No distance LOD or QEM decimation.
- Render tiles contain **32 × 32 × 32** cells and read a two-sample halo.
- Surface packets contain shared positions/normals/indices plus per-triangle 16-bit material IDs and flags.
- Only source edits invalidate intersecting tiles. An unchanged geometry hash keeps its GPU allocation.
- Workers mesh immutable snapshots. Vulkan allocation, upload and draw submission stay on the render thread.
- Replacement vertex buffers are uploaded before the previous tile buffer is released.
- Vulkan uses a depth attachment, so tunnels, overhangs and intersecting geometry can be depth-tested.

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
- bounded worker scheduler and CPU/GPU memory budgets;
- camera-frustum tile streaming and cache eviction;
- shader cutaway, section caps and fog-of-war;
- resize-safe Vulkan swapchain recreation;
- automated geometry/seam tests and target-GPU performance measurements.

## BRUTAL dependencies

The NuGet versions are pinned to the package versions used by the BRUTAL samples in the fork. The repository-level NOTICE.txt and LICENSE.txt retain the upstream notices.
