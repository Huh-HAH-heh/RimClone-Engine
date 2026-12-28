# Terrain status

**Runtime: SparseBrick SDF raymarch is enabled with a limited centered resident window.**

The application renders the landscape directly from the authoritative 3D density source. A background worker selects and samples source pages, Vulkan uploads persistent storage buffers, and the fragment shader raymarches the field on the GPU each frame. The GUI remains active.

## Active rendering path

- One authoritative `TerrainWorldData` source at 1 m sample spacing.
- Procedural landform, caves, shafts, materials and sparse editable 16³ source blocks.
- 8³ SparseBrick pages with a page table, signed density and material/flag channels.
- Persistent Vulkan storage buffers; only changed pages are uploaded after committed edits.
- Fullscreen GPU SDF raymarch with trilinear sampling, filtered normals and directional lighting.
- Camera navigation, horizontal slice, normal diagnostics and brush preview/edit path are restored.

## Initial resident window

The first runtime window is deliberately constrained to **384 × 384 m**, centered at the world origin, with the full 100 m vertical range. The source world itself remains 4608 × 4608 × 100 m.

The window limit is a memory guard, not a change to source resolution or world dimensions. It reduces the maximum possible page-table domain to 48 × 13 × 48 pages. The snapshot only allocates selected pages plus a one-page sampling halo.

The initial camera distance is tuned for this centered window. Regions outside it are not streamed yet; moving the resident window across the entire world is a later task.

## Current CPU/GPU split

- CPU worker: procedural source evaluation, page selection, density/material sampling and snapshot construction.
- CPU/render thread: one-time Vulkan resource creation and upload; small incremental uploads for changed pages.
- GPU: per-pixel ray generation, SDF sampling, raymarch, normal reconstruction, lighting and final terrain shading.

This is a working GPU rendering path, but it is **not fully GPU-driven terrain generation** yet. Source evaluation and initial page preparation still run on the CPU.

## Remaining validation and limitations

- Build and run on the target Windows machine; runtime behavior has not been verified in this environment.
- Validate surface continuity, caves, tunnels, detached solids and resident-window boundaries.
- Add sliding/streamed resident windows for the full 4608 m world.
- Move procedural density evaluation and edit evaluation to the GPU in a staged way.
- Add reliable save/load for edited sparse source pages.
- Measure actual page count, GPU allocation, frame time and memory on the target GPU.
