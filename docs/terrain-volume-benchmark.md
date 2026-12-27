# Sparse Brick terrain renderer

Sparse Brick is the active terrain renderer. It draws the terrain directly from the
signed-distance field (SDF) stored in persistent Vulkan storage buffers. The frame
uses one fullscreen triangle and a fragment-shader raymarch; it does not build or
upload a triangle mesh for the terrain surface.

## Active rendering path

- The source remains `TerrainWorldData`: density, material IDs and flags.
- The renderer stores the density field in 8³ pages. Density uses signed Q8 values
  (1/256 m); material ID and flags share a 32-bit sidecar value.
- The page table maps the resident volume window to packed physical pages.
- A fullscreen Vulkan fragment shader evaluates camera rays, samples the SDF,
  refines the first surface hit, calculates a finite-difference normal and shades
  the selected material.
- Camera input uses the existing `CameraController` and `CameraBindings`.
  Keyboard movement, orbit, pan, wheel zoom and speed modifiers are shared with
  the former mesh path.
- The horizontal section is a GPU raymarch clip. It does not rebuild terrain data.
- The lighting shader uses the current solar direction, direct intensity and the
  configured base terrain tint.

## Resident volume window

The current capture window is 1536 × 1024 × 100 m, centered on the world origin.
It covers the central massif and the primary cave/shaft network. The source world
remains 4608 × 4608 × 100 m.

Camera target movement and brush edits are limited to this resident window. The
renderer does not yet stream new page columns while the camera travels across the
remaining world. This is an explicit current limit, not a hidden draw-distance
cull: the UI shows the active bounds and the editor reports when the cursor is
outside them.

The page table is dense over the resident window, while the physical brick array
contains only selected pages. A brush can update only pages already assigned in
that resident page table. Dynamic allocation of new physical pages and camera-driven
window shifting are the next storage/streaming layer.

## Brush editing and source synchronization

All existing brush implementations are kept:

- Raise and Lower modify the source density.
- Carve and Fill apply the existing smooth CSG operations.
- Smooth uses the six-neighbour density average.
- Flatten blends density toward the selected plane.
- Paint updates the material ID of solid samples.

The existing editor input, camera raycast, brush radius, strength, material picker,
front/back surface-side readout and brush cursor remain in use. Edits are built on
a worker-owned world fork and committed against the source revision. Sparse mode
does not run the mesh LOD invalidation/build pipeline.

After a successful commit:

1. The changed source bounds are queued.
2. An immutable source snapshot is captured for that revision.
3. Only resident 8³ pages intersecting those bounds (plus a one-sample halo) are
   rebuilt on a worker.
4. A staging buffer contains the changed signed-distance and material/flag values.
5. The render command buffer copies those pages into the existing GPU SSBOs.
6. Explicit host-to-transfer, fragment-read-to-transfer-write and
   transfer-write-to-fragment-read barriers protect the update.
7. Staging allocations remain alive until the frame fence has completed.

The full Sparse Brick buffers stay resident. A brush does not recreate the page
table, re-upload all pages, or rebuild a mesh. The source brush operation itself
still runs on the CPU worker so that world state, save data and existing operation
semantics remain authoritative; the render and surface reconstruction are GPU
raymarching. Moving the brush kernels themselves to Vulkan compute is a separate
future step.

## Edit history and diagnostics

Up to 12 recent brush edits are sent through a small persistent marker SSBO. The
raymarch shader draws each previous stroke ring and its changed-volume bounds.
This does not use the old auxiliary triangle marker mesh.

The settings panel exposes SDF normal visualization. An optional backface mode
colors surfaces whose outward SDF normal faces away from the camera. This replaces
mesh triangle wireframe, which has no direct equivalent when the surface is not
triangulated.

The run logs are written under `RimClone.Engine/logs/<run-id>/`. The `[BENCH]`
stream records snapshot creation, selected pages, GPU buffer uploads, brush source
commits, changed page counts, marker uploads, frame timing windows and GPU
timestamp windows. The normal engine and camera diagnostics remain available.

## Run

```powershell
dotnet run --project .\RimClone.Engine
```

The app requests its Sparse Brick snapshot at startup. When it is ready, the editor
can be enabled with F4 or the editor panel. Select a brush, radius, strength and
material, then use the left mouse button on the resident terrain. F1 restores the
normal surface view; F2 enables the horizontal SDF section; F3 toggles the section
panel; F4 toggles the editor.

NanoVDB is not part of the active renderer path and its external converter is not
required for Sparse Brick.

## Current limitations

- The resident volume window is fixed to the central 1536 × 1024 × 100 m area;
  dynamic page streaming and shifting the window are not implemented yet.
- Only physical pages already present in the resident page table can be updated.
  Creating new pages in previously unallocated air/void regions requires the
  future GPU page allocator.
- Brush kernels still execute on a CPU worker and update the GPU through incremental
  page copies. Surface reconstruction and rendering are on the GPU.
- Raymarch shading uses finite-difference SDF normals and the current solar
  direction; mesh-only effects such as triangle wireframe are replaced with SDF
  normal/backface diagnostics.
- NanoVDB remains optional experimental code, not a second active path.

## Validation

The CPU-side terrain tests remain relevant for the source density, brush operations,
storage snapshots and page packing:

```powershell
dotnet run --project .\RimClone.Engine.Terrain.Tests
```

The change also needs a real Vulkan run on the target GPU to validate GLSL compilation,
storage-buffer limits, frame-fence staging lifetime, brush page updates and visual
parity. A local build/runtime validation was not available in the editing environment.
