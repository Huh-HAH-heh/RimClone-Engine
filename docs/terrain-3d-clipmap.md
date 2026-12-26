# 3D terrain clipmap - first two levels

Status: **1 m / 2 m density rings, regular Surface Nets pages and GPU-driven visibility/indirect submission are source-connected; 2:1 transition geometry and target-device runtime validation remain incomplete**.

## Fixed first-stage layout

- Fine level: 1 m sample spacing, 64³ samples (64 m per axis).
- Coarse level: 2 m sample spacing, 64³ samples (128 m per axis).
- Both origins are snapped to the shared 2 m world lattice. Every coarse sample that lies inside the fine volume therefore has an exactly coincident fine sample.
- Each level owns an independent 3D toroidal offset. Physical texture coordinates are `(logical + ringOffset) mod 64`.
- The window follows the orbit focus / terrain target, not the camera eye. The eye can be tens of metres above the terrain and moves during a pure orbit; centering the vertical clipmap on it can place the entire SDF window above the surface and trigger needless page rebuilds.
- Focus motion is quantized to the shared 2 m lattice so the two nested levels never drift out of alignment.

## Region updates

`TerrainClipmap3D.Update` computes the new world origin and emits texture-space boxes for the newly exposed volume. The difference is split into disjoint X, Y and Z slabs; overlap ranges are excluded from later slabs so no sample is scheduled twice. Each logical interval is split at the physical ring boundary before being emitted. A normal 3-axis shift emits at most 24 boxes (three slabs, each split into at most eight wrapped boxes).

A shift of 64 or more cells in any axis invalidates the complete level. A stationary focus emits no boxes. Each region carries the world sample coordinate corresponding to its texture-space minimum.

## GPU density update path

The renderer passes the orbit focus / terrain target to `TerrainGpuDensityStorage.Record`, not the elevated eye position. In the attached run, the eye-centered fine clipmap began around Y=100 while the raycast hit surface was around Y=87; that vertical placement could exclude the terrain being viewed. The corrected anchor keeps the volume centered around the selected terrain focus and remains stationary during a pure camera orbit. Two 64³ R32F 3D storage images hold the fine and coarse density rings. Two additional 64³ scratch images are reserved for race-free smoothing. The compute shader fills arbitrary destination sub-boxes from a world-space sample origin, sample spacing, and physical texture offset. Logical samples are mapped through the toroidal offset in the shader.

Committed brush operations are retained in a GPU-side runtime edit log. A newly exposed region is regenerated from the procedural field and then receives all intersecting committed operations in their original order. New operations are applied to the currently resident rings before newly exposed regions are overwritten, then replayed into those regions; this avoids applying the same stroke twice to a sample that is exposed in the same frame. `Smooth` uses canonical-to-scratch and scratch-to-canonical dispatches rather than racing reads and writes in the same image. The original fixed validation volume and its readback path remain separate.

The uploaded performance run above predates the 2026-12-26 GPU-driven rendering integration: at that time the CPU LOD selector and indexed tile uploads still ran beside the GPU clipmap. The current main application loop no longer calls CPU LOD selection, CPU terrain mesh upload, CPU active-chunk draw-list publication, or CPU terrain wireframe/marker draws. Runtime verification of the GPU-only rendering path is still pending.

The coarse Surface Nets shader currently omits cells in the inner 2 m volume with the stated intent that a transition pass will replace them. No 13-point 2:1 transition pass is currently dispatched by the GPU Surface Nets implementation; the existing CPU Transvoxel mesher is a separate path and does not stitch these GPU pages. Therefore the rendered clipmap is still topologically incomplete. The edit log is runtime state and is not yet a serialized world-save format.

## GPU density stage-one validation

Startup now records the actual 65^3 fine and coarse clipmap density images into a readback buffer, together with a dedicated 64^3 diagnostic brick. The diagnostic brick spans the central surface and cave bands instead of sitting wholly below the surface.

Before Surface Nets geometry is allowed to draw, the completed frame fence gates a readback validation pass. It checks:
- all 64^3 base density samples against the CPU reference;
- that the selected test brick actually exercises non-zero surface-noise contributions;
- known lower, middle and upper cave-interior probes;
- an independent GPU Raise snapshot and the subsequent Lower round-trip;
- bit-identical overlapping density samples for volumes shifted on X, Y and Z;
- every texel in both real 65³ clipmap storage images against the CPU reference (2 × 65³ comparisons);
- exact equality between fine and coarse values on their shared 2 m lattice.

The shader hash explicitly reproduces the signed 32-bit arithmetic-shift behavior of the CPU noise hash; unsigned logical shifts produced different noise values for negative hash bit patterns. The readback copies density only for this startup validation. No geometry arrays are copied back. Surface Nets drawing remains disabled until all checks pass; a failed check emits DENSITY_GPU_VALIDATION status=FAIL and DENSITY_GPU_NOT_READY.

These checks are implemented but still require execution on the target Vulkan device. A source-level test or a CPU-only run does not prove the GPU result.

## Verification currently present

The local terrain test program checks:
- initial full coverage of both levels;
- no writes for a stationary camera;
- exact exposed-sample counts for diagonal movement;
- disjoint, in-bounds region boxes and world-origin mapping;
- positive and negative movement;
- a physical texel retaining its world position through a toroidal shift;
- positive wrap at the physical texture end;
- exact nesting of the 1 m and 2 m sample lattices in their overlap, including odd camera coordinates;
- full invalidation after a jump larger than the clipmap extent.

The planner and tests are statically inspected in source; they have not been executed here. The focus-anchor regression test was added but not run with the local .NET 10 SDK. The new density readback checks also have not yet been executed on the target Vulkan GPU. ShaderC/Vulkan runtime validation remains a required external verification step.

## Frame pacing

- The swapchain prefers Vulkan MAILBOX when the surface supports it and permits at least three images; otherwise it falls back to FIFO. The selected mode and image count are logged as SWAPCHAIN_READY.
- Existing settings migrate to a 60 FPS software cap. The display settings page can change the cap or set 0 for no software limit.
- The limiter runs after present and waits through Glfw.WaitEventsTimeout; window/input events wake it early and the deadline is rechecked. It does not use Thread.Sleep, Task.Delay, or a busy-spin loop.
- MAILBOX avoids FIFO's queueing behavior when a frame misses a refresh interval, but it cannot guarantee 60 FPS when CPU/GPU work exceeds the 16.67 ms budget. Acquire, submit and present timing are recorded separately.

## Current GPU LOD coverage

- The implemented GPU clipmap currently has only two 64-cell levels: 1 m (64 m extent) and 2 m (128 m extent). This is local-detail coverage, not world-scale LOD for the 4.6 km world.
- The 2:1 transition geometry at the 1 m / 2 m boundary is still missing. Do not add farther 4 m+ rings until that seam is implemented and validated; otherwise the renderer risks visible cracks or overlapping surfaces.

## Still required before calling this a working rendered clipmap

1. Implement and validate the six 2:1 transition faces between the 1 m and 2 m GPU levels.
2. Validate that the GPU culling pass and single multi-draw indirect submission remain correct under camera movement, toroidal shifts, brush edits and page retirement. The main loop is already disconnected from CPU LOD selection and CPU terrain draws; do not reconnect that path as a fallback.
3. Persist the runtime edit log in the world-save format and compact old edits without changing their result.
4. Add explicit mesh-index overflow detection for the fixed 262,140-index page cap.
5. Run ShaderC compilation and Vulkan validation-layer tests on the user's runtime GPU.

Do not add 4 m / 8 m levels until two-level data persistence, mesh updates, and transition seams are verified.


## GPU-driven visibility and submission — source integration, 2026-12-26

Surface Nets writes a world-space AABB for each generated GPU page into the persistent bounds buffer. The same compute pipeline family uses a dedicated visibility pass: camera target/orientation/projection constants are uploaded, then the shader calculates the frustum planes and the planet-curvature margin on GPU. Each page's indirect instance count is set to zero or one. No page bounds, visible-page IDs or geometry are read back.

The render pass submits the fixed 16-command indirect array with one multi-draw indirect command. Vulkan multiDrawIndirect is queried and explicitly enabled; unsupported devices fail initialization rather than using CPU chunk traversal. Pool retirement waits against the shared indirect pool's last-use serials in both frame slots.

There is currently one material group because the GPU SDF/Surface Nets path has no material-ID field yet. Multi-material grouping is therefore not claimed as complete. The main loop no longer schedules CPU LOD selection or CPU terrain mesh uploads/draws, but CPU editor/world-source operations remain outside the visibility/submission path.

This is source integration only. .NET compilation, ShaderC compilation, Vulkan validation layers, and target-device profiling have not yet passed. The 1 m / 2 m 2:1 transition geometry remains missing, so this must not be treated as a fully accepted rendered clipmap.
