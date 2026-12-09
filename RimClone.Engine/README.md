# RimClone Engine

Standalone C# engine prototype built on the BRUTAL framework. The application currently runs a small editable volumetric terrain scene through a custom Vulkan renderer.

## Terrain vertical slice

The terrain implementation follows this pipeline:

~~~text
procedural base + sparse 3D edits
             |
             v
immutable source snapshot (0.20 m isotropic samples)
             |
             v
32³ Surface Nets tile + 2-sample halo
             |
             v
CPU surface packet
positions / normals / indices / MaterialId / Flags per triangle
             |
             v
material draw ranges
             |
             v
persistent VMA vertex buffer per tile
             |
             v
Vulkan depth-tested draw + Dear ImGui
~~~

Current implementation:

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

The demo scene contains rolling terrain, a horizontal tunnel and a small rock bridge. The ImGui panel and keyboard controls expose a carve brush and a material paint brush.

## Controls

- **Menu button** in the top bar or **ESC** — open/close the main menu.
- **Resume** — return to the terrain viewport.
- **Settings** — open the terrain and camera controls panel.
- **Close panel** — return to the viewport.
- **RMB + drag** — rotate the terrain.
- **Mouse wheel** — zoom.
- **E** — carve the test sphere.
- **Carve test sphere** — remove terrain in the demo.
- **Paint ore patch** — change the material ID of solid samples in a local brush.

## Requirements

- .NET 10 SDK.
- Windows x64 is the first target.
- Vulkan-capable GPU and current graphics drivers.
- Visual Studio 2026 or a compatible .NET 10 IDE.

## Run

From the repository root:

~~~powershell
dotnet run --project .\RimClone.Engine\RimClone.Engine.csproj -c Release
~~~

## Current scope and known gaps

This is the first terrain integration slice, not the completed large-world terrain runtime.

Not implemented yet:

- loading the original 2304 × 2304 m RimClone world data;
- save/load format for procedural parameters and sparse edits;
- general CSG brushes, arbitrary mesh-to-field conversion and detached fragments;
- fixed-size bounded worker scheduler and global CPU/GPU byte budgets;
- camera-frustum-driven tile streaming and cache eviction;
- shader cutaway, section caps and fog-of-war;
- resize-safe Vulkan swapchain recreation;
- automated geometry/seam tests and target-GPU performance measurements.

The 0.20 m source pitch is finite: features narrower than one sample interval are not guaranteed to survive sampling. This demo intentionally uses a small local world so the full source-to-GPU path can be inspected before adding world streaming and the original map.

## BRUTAL dependencies

The NuGet versions are pinned to the package versions used by the BRUTAL samples in the fork. The repository-level NOTICE.txt and LICENSE.txt retain the upstream notices.
