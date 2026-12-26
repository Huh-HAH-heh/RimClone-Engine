# 3D terrain clipmap - first two levels

Status: **camera-driven GPU density residency is being introduced; geometric rendering and transition stitching remain incomplete**.

## Fixed first-stage layout

- Fine level: 1 m sample spacing, 64³ samples (64 m per axis).
- Coarse level: 2 m sample spacing, 64³ samples (128 m per axis).
- Both origins are snapped to the shared 2 m world lattice. Every coarse sample that lies inside the fine volume therefore has an exactly coincident fine sample.
- Each level owns an independent 3D toroidal offset. Physical texture coordinates are `(logical + ringOffset) mod 64`.
- Camera motion is quantized to the shared 2 m lattice so the two nested levels never drift out of alignment.

## Region updates

`TerrainClipmap3D.Update` computes the new world origin and emits texture-space boxes for the newly exposed volume. The difference is split into disjoint X, Y and Z slabs; overlap ranges are excluded from later slabs so no sample is scheduled twice. Each logical interval is split at the physical ring boundary before being emitted. A normal 3-axis shift emits at most 24 boxes (three slabs, each split into at most eight wrapped boxes).

A shift of 64 or more cells in any axis invalidates the complete level. A stationary camera emits no boxes. Each region carries the world sample coordinate corresponding to its texture-space minimum.

## GPU density update path

The renderer now passes the actual orbit-camera position to `TerrainGpuDensityStorage.Record`. Two additional 64³ R32F 3D storage images are allocated, one per clipmap level. The existing density compute shader can fill arbitrary destination sub-boxes using a world-space sample origin, sample spacing, and physical texture offset. The planner's newly exposed boxes are dispatched independently; stationary frames emit no clipmap dispatches. The original fixed validation volume and its readback path remain separate.

This is a density-residency step only. The current Surface Nets instance still consumes the original fixed validation volume; it does not yet build or draw meshes from the moving clipmap images.

## Verification currently present

The local terrain test program checks:
- initial full coverage of both levels;
- no writes for a stationary camera;
- exact exposed-sample counts for diagonal movement;
- disjoint, in-bounds region boxes and world-origin mapping;
- positive and negative movement;
- a physical texel retaining its world position through a toroidal shift;
- positive wrap at the physical texture end;
- exact nesting of the 1 m and 2 m sample lattices in their overlap;
- full invalidation after a jump larger than the clipmap extent.

The planner and tests are statically inspected in the committed source. They have not been executed with the local .NET 10 SDK in this environment.

## Frame pacing

- The swapchain remains in Vulkan FIFO present mode (VSync), which caps presentation at the monitor refresh rate.
- `EngineSettings.FrameRateLimit` adds an optional lower ceiling: VSync-only (0), 30, 45, 60, 90, 120, 144, or 240 FPS.
- The limiter runs after present and waits through `Glfw.WaitEventsTimeout`; window/input events wake it early and the deadline is rechecked. It does not use `Thread.Sleep`, `Task.Delay`, or a busy-spin loop.
- A target above the monitor refresh rate cannot exceed FIFO's refresh cap.

## Still required before calling this a working rendered clipmap

1. Apply committed terrain edits to newly exposed samples. The current brush queue only edits the legacy validation volume; without replay/persistent edits, moving the density ring would lose deformations.
2. Give mesh cells stable toroidal identities and update only mesh cells affected by changed density boxes. The existing Surface Nets pool remains eight fixed 32³ pages.
3. Build and draw separate 1 m and 2 m geometry from the clipmap density images.
4. Implement and validate the 2:1 transition surface between the 1 m and 2 m levels (Transvoxel or an equivalent transition-cell path). Shared sample positions alone do **not** prove triangle stitching.
5. Run ShaderC compilation and Vulkan validation-layer tests on the user's runtime GPU.

Do not add 4 m / 8 m levels until two-level data persistence, mesh updates, and transition seams are verified.
