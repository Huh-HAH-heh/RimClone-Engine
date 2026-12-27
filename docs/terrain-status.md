# Terrain status

**Runtime mode: terrain image rendering is intentionally disabled.**

The application keeps its Vulkan window and ImGui interface, but does not build a terrain snapshot, upload terrain source pages, or draw the landscape. The window is cleared to the configured background color and only the interface is rendered.

## Preserved source foundation

- One authoritative sparse 3D density field with 1 m source pitch.
- Procedural landform, cave and shaft density functions.
- Sparse editable 16³ storage blocks with density, material and flag channels.
- CPU brush operations and copy-on-write edit support.
- The previous SparseBrick raymarch implementation and Transvoxel/mesh code remain in the repository for later repair and rework.

## Disabled runtime path

- Automatic SparseBrick snapshot creation.
- CPU page sampling/building for the renderer.
- Terrain page and marker uploads to Vulkan.
- Fullscreen SDF raymarch draw.
- Terrain raycast editing and SDF page patch scheduling.

## Before enabling terrain rendering again

- Build and run the application on the target Windows machine.
- Reintroduce the rendering path in small, independently verifiable stages.
- Validate page residency, out-of-window edits, shader sampling and GPU memory limits.
- Validate caves, tunnels, disconnected solids and boundaries.
- Verify camera responsiveness and stable memory use.
