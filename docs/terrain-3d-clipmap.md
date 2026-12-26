# 3D terrain clipmap - first two levels

Status: **1 m / 2 m density rings and regular Surface Nets pages are connected; focus anchoring is corrected; 2:1 transition geometry, GPU-only cutover and runtime validation remain incomplete**.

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

The uploaded run also proves the renderer is still in a staged dual-path state: the legacy CPU LOD path selected about 75,475 leaves and continued uploading indexed tile meshes while the GPU clipmap rebuilt its own pages. The frame renderer explicitly draws both the active CPU chunk list and the GPU Surface Nets pool. The report peaked at about 2.88 GiB working set, 2.21 GiB managed heap and 2.94 GiB/s managed allocations. This is not a GPU-only cutover and the legacy path must be retired only after the GPU transition path is valid.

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

- The swapchain remains in Vulkan FIFO present mode (VSync), which caps presentation at the monitor refresh rate.
- `EngineSettings.FrameRateLimit` adds an optional lower ceiling: VSync-only (0), 30, 45, 60, 90, 120, 144, or 240 FPS.
- The limiter runs after present and waits through `Glfw.WaitEventsTimeout`; window/input events wake it early and the deadline is rechecked. It does not use `Thread.Sleep`, `Task.Delay`, or a busy-spin loop.
- A target above the monitor refresh rate cannot exceed FIFO's refresh cap.

## Still required before calling this a working rendered clipmap

1. Implement and validate the six 2:1 transition faces between the 1 m and 2 m GPU levels.
2. Stop the legacy CPU LOD selector / mesher / indexed uploads from running in parallel once the GPU path provides complete coverage; keep only a deliberate fallback during bring-up.
3. Persist the runtime edit log in the world-save format and compact old edits without changing their result.
4. Add explicit mesh-index overflow detection for the fixed 262,140-index page cap.
5. Run ShaderC compilation and Vulkan validation-layer tests on the user's runtime GPU.

Do not add 4 m / 8 m levels until two-level data persistence, mesh updates, and transition seams are verified.
