# Terrain storage

## Data model

The terrain is a logical 3D sample matrix. World-space sample spacing is fixed at **0.20 m** on all axes. A sample has three independent channels:

- **Density** (short, scale 256): positive is solid, negative is air, zero is the extracted boundary.
- **MaterialId** (ushort): material at a solid sample.
- **Flags** (ushort): simulation/gameplay bits independent from the renderer.

The matrix is not allocated as one world-sized array. It is addressed in **16 × 16 × 16 sample storage blocks** (3.2 m per side). A block can be imported with `LoadBlock` or created on first edit. Its channels are dense contiguous arrays, allocated on first use. Unmodified channels continue to read from the base terrain sampler. Imported channels use X-fastest, then Y, then Z layout; an empty channel falls back to the base sampler (or zero flags).

Storage pages use BRUTAL.Collections NativeList<T>. A page is immutable after publication. An edit clones only the affected page and replaces its reference in the world index. A worker snapshot retains references to the old pages until it has finished reading them; old native allocations are released when the page becomes unreachable.

## Source and render tiles

Storage blocks and render tiles have separate sizes:

- Storage block: **16³ samples**.
- Render tile: **32³ cells** (6.4 m per side).
- Mesher halo: **2 samples** on each side.

Before meshing a tile, TerrainWorldData.CaptureTile copies references to only the storage pages intersecting that tile and its halo. The worker reads this compact immutable snapshot; it never queries the mutable world dictionary.

## Residency and updates

TerrainSurfaceCache tracks the render tiles currently loaded by the caller:

- LoadTiles builds only the requested render tiles.
- UnloadTiles removes only the requested tiles.
- An edit expands its changed sample bounds by the mesher halo and checks only the intersecting tile coordinates.
- Only tiles already in the loaded set are rebuilt. An unloaded tile is left alone and will be built from the latest source data when it is loaded again.
- Worker tasks return packets without changing the cache. Commit applies results on the owning/render thread and ignores tiles unloaded while a build was running.
- The renderer's geometry hash continues to prevent redundant GPU uploads.

The demo explicitly supplies its four render tiles at startup. The cache itself never enumerates the world dimensions. A camera-driven streamer will supply the resident coordinate list as the camera moves; the current orbit camera does not yet move through a large world.

## Current limitations

- The base sampler is still the small procedural demo terrain. `LoadBlock` is the import boundary for real source data, but the original world file reader and conversion are not implemented yet.
- World dimensions are finite and configured at construction; a future world loader will provide the actual dimensions and source data.
- The tile load API is synchronous in this prototype. Large streaming batches need to go through a bounded worker queue.
- Save/load, persistence of edited blocks, GPU memory budgets and frustum-driven residency are not implemented yet.
