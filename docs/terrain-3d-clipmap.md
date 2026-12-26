# 3D terrain clipmap - first two levels

Status: **addressing/scheduling groundwork implemented; GPU residency and surface transition rendering are not yet wired**.

## Fixed first-stage layout

- Fine level: 1 m sample spacing, 64³ samples (64 m per axis).
- Coarse level: 2 m sample spacing, 64³ samples (128 m per axis).
- Both origins are snapped to the shared 2 m world lattice. Every coarse sample that lies inside the fine volume therefore has an exactly coincident fine sample.
- Each level owns an independent 3D toroidal offset. Physical texture coordinates are `(logical + ringOffset) mod 64`.
- Camera motion is quantized to the shared 2 m lattice so the two nested levels never drift out of alignment.

## Region updates

`TerrainClipmap3D.Update` computes the new world origin and emits texture-space boxes for the newly exposed volume. The difference is split into disjoint X, Y and Z slabs; overlap ranges are excluded from later slabs so no sample is scheduled twice. Each logical interval is split at the physical ring boundary before being emitted. A normal 3-axis shift emits at most 24 boxes (three slabs, each split into at most eight wrapped boxes).

A shift of 64 or more cells in any axis invalidates the complete level. A stationary camera emits no boxes. Each region also carries the world sample coordinate corresponding to its texture-space minimum, which is the origin needed by a GPU fill dispatch.

## Verification currently present

The local terrain test program checks:
- initial full coverage of both levels;
- no writes for a stationary camera;
- exact exposed-sample counts for diagonal movement;
- disjoint, in-bounds region boxes and world-origin mapping;
- positive and negative movement;
- a physical texel retaining its world position through a ring shift;
- exact nesting of the 1 m and 2 m sample lattices in their overlap;
- full invalidation after a jump larger than the clipmap extent.

## Still required before calling this a working rendered clipmap

1. Allocate the two level density images on the GPU and dispatch density generation only for the emitted boxes. The current `TerrainGpuDensityStorage` remains the stationary 64³ validation volume.
2. Store committed edits independently of either moving window and apply them to newly exposed samples. The current brush queue only edits the validation volume.
3. Give mesh cells stable toroidal identities and update only mesh cells affected by changed density boxes. The existing Surface Nets pool still represents eight fixed 32³ pages.
4. Implement and validate the 2:1 transition surface between the 1 m and 2 m levels (Transvoxel or an equivalent transition-cell path). Shared sample positions alone do **not** prove triangle stitching.
5. Run ShaderC compilation and Vulkan validation-layer tests on the user's runtime GPU.

Do not add 4 m / 8 m levels until the two-level data, brush persistence, mesh updates, and transition seams are verified.
