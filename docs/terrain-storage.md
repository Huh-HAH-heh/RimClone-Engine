# Terrain storage

## World layout

The world follows the previous project's 12 × 12 regional layout. Each region covers 192 × 192 metres, giving a 2304 × 2304 metre world with a 50 metre vertical range.

Each region owns a 192 × 192 page of macro surface heights stored in decimetres. These pages are compact source data, not the final render mesh. The signed density field is sampled at 0.20 m on X/Y/Z. Its near-surface sampler adds deterministic sub-metre relief directly at density sample coordinates; no full 20 cm height atlas is allocated.

## Data per sample

- Density: signed short, scaled by 256. Positive is solid; negative is air.
- MaterialId: ushort.
- Flags: ushort for simulation/gameplay data.

Storage pages are dense 16 × 16 × 16 channels backed by BRUTAL.Collections NativeList<T>. The channels are allocated independently. A page is immutable after publication; an edit copies only affected pages and replaces their region directory entries.

Untouched density is evaluated by TerrainBaseSampler. Edited/imported samples override that base through sparse copy-on-write blocks.

## Tunnels and volumetric geometry

The old canyon, mesa, basin, strata and tunnel layout is reconstructed in the new signed density field. Lower and upper tunnel passages, chambers and their connector are negative-density air volumes inside positive-density rock.

The F2 showcase meshes a 128 × 50 × 25.6 m slice around the central tunnel system at the full 20 cm source pitch. The slice is clipped only in the immutable render snapshot, exposing the internal tunnels on its section faces. The authoritative world density remains unchanged.

## Render path

- Region: 192 × 192 m.
- Storage page: 16³ samples (3.2 m).
- Render tile: 32³ cells (6.4 m).
- Mesher halo: two samples.
- F1: 8 m full-world overview mesh.
- F2: actual 20 cm 3D density section with exposed cap faces.

The section boundary is aligned to tile edges. Neighbour tiles own the crossing edges at the clip boundary, and the clip is retained in the tile cache for later dirty rebuilds. Unchanged geometry hashes keep their GPU buffers.

## Not implemented yet

- camera-frustum streaming of arbitrary fine tiles over the entire world;
- moving section plane and patterned cutaway shader;
- save/load streaming for region and edited density pages;
- bounded worker scheduler for general edits, cancellation and backpressure;
- byte-bounded CPU/GPU cache and LRU eviction;
- automated geometry/seam tests and full Release build.
