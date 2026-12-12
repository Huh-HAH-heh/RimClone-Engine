# Terrain storage

## One world, one scalar field

The authoritative world is a single `TerrainWorldData` instance covering 4608 × 4608 × 100 metres. Its logical sample pitch is 0.20 m on X/Y/Z.

The only default terrain source is `TerrainDensitySource.GetDensity(x,y,z)`. It evaluates one deterministic 3D scalar field: base landform, central massif, ridge belt, caldera, mesa, basin, escarpment, caves and shafts are combined into the same density value.

There is no separately stored heightmap and no per-region height directory. The old `TerrainWorldRegion.SurfaceHeightDm` pages have been removed.

## Sparse sample storage

`TerrainWorldData` owns one dictionary keyed by global `TerrainStorageCoord(X,Y,Z)`. A key addresses a 16 × 16 × 16 sample block (3.2 m per side). Blocks are sparse copy-on-write storage pages for imported or edited channels:

- Density: signed short, quantized at 256 units per density metre.
- MaterialId: ushort.
- Flags: ushort for gameplay/simulation data.

Each allocated channel contains 4,096 values (8 KiB payload per channel). The complete 4608 × 100 × 4608 m lattice contains 265,974,728,181 logical samples. A dense short density array would require about 495.4 GiB, so the world does not allocate that array. Unallocated samples are evaluated by the single default density function; explicit blocks override those samples through the same `TerrainWorldData.GetDensity`, `GetMaterialId` and `GetFlags` APIs.

Render tiles and tile snapshots are address ranges and read caches only. They do not own a separate height source or define different world geometry.

## Surface extraction

`TerrainWorldSurfaceBuilder` extracts the visible boundary wherever the scalar field changes between solid and air. The same field contains exterior terrain, cliffs, overhangs, caves and openings. The present global overview samples the field at 6 m for the render mesh while preserving the 20 cm logical source pitch. Narrow features smaller than the overview sampling interval may not appear until fine tile streaming/refinement is implemented.

The GPU stores this derived surface in a persistent VMA vertex buffer. Changing the horizontal section does not rebuild the CPU mesh or upload another buffer.

## Horizontal section

F1 draws the complete surface. F2 draws that exact same surface but enables a fragment-shader test that discards fragments below the selected Y. The slider changes only the section-height push constant. There is no extra cap mesh, upper-volume mesh, second packet or rebuild button. Cave and overhang walls are already part of the source surface and become visible where they border air above the clipping plane.

## Runtime diagnostics

Settings → Performance reports:
- logical X/Y/Z sample dimensions and source pitch;
- theoretical dense-memory equivalents;
- actual sparse block count;
- allocated Density/Material/Flags channels and their payload sizes;
- derived CPU packet payload;
- resident GPU vertex-buffer payload.

Payload figures exclude NativeList, dictionary, managed-object, VMA and driver metadata.
