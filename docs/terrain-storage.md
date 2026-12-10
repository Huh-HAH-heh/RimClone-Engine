# Terrain storage

## World layout

The world uses a 24 × 24 regional layout. Each region covers 192 × 192 metres, giving a 4608 × 4608 metre world (21.23 km²) with a 50 metre vertical range.

Each region owns a 192 × 192 page of macro surface heights stored in decimetres. Across 576 regions this is 21,233,664 height samples, or 42,467,328 bytes (40.50 MiB) of ushort payload. These pages are compact source data, not the final render mesh. The signed density lattice contains 133,252,807,931 virtual nodes at 0.20 m on X/Y/Z. A dense short density array would require about 248.20 GiB; storing density, material and flags densely would require about 744.61 GiB. None of those dense arrays is allocated: untouched density is evaluated from the compact height pages and procedural cave volumes.

## Data per sample

- Density: signed short, scaled by 256. Positive is solid; negative is air.
- MaterialId: ushort.
- Flags: ushort for simulation/gameplay data.

Storage pages are sparse 16 × 16 × 16 channels backed by BRUTAL.Collections NativeList<T>. The channels are allocated independently. A block contains 4,096 samples per allocated channel (8 KiB payload per channel). The world has 33,223,696 possible 16³ block addresses; only edited/imported blocks are allocated. A page is immutable after publication; an edit copies only affected pages and replaces their region directory entries.

Untouched density is evaluated by TerrainBaseSampler. Edited/imported samples override that base through sparse copy-on-write blocks.

## Tunnels and volumetric geometry

Macro terrain is generated from deterministic multi-scale noise fields with domain warping. The active generator places a stepped mesa and escarpments, a rimmed basin, an alpine ridge belt, rolling hills and branching valley channels; repeated parallel canyon bands are not used. Lower and upper tunnel passages, chambers and their connector remain negative-density air volumes inside positive-density rock. The F2 showcase adds a roughly 116 m-long vertical escarpment to the density field, with two exposed cave levels, ellipsoidal chambers, capsule galleries, a vertical connecting shaft and a lower branch. Rock is added with a solid SDF union and caves are carved from that volume.

The F2 showcase meshes a 128 × 50 × 25.6 m slice around the central tunnel system at the full 20 cm source pitch. The slice is clipped only in the immutable render snapshot, exposing the internal tunnels on its section faces. The authoritative world density remains unchanged.

## Runtime memory diagnostics

Settings → Performance reports the actual number of allocated edit blocks and the Density/Material/Flags channel counts and payload bytes separately. It also reports CPU packet-array payload and resident Vulkan vertex-buffer payload. These are data payload estimates; NativeList, dictionary, managed-object, VMA and driver metadata are not included. The panel explicitly distinguishes the theoretical dense SDF equivalent from the procedural source that is actually allocated.

## Render path

- Region: 192 × 192 m.
- Storage page: 16³ samples (3.2 m).
- Render tile: 32³ cells (6.4 m).
- Mesher halo: two samples.
- F1: 6 m full-world overview mesh sampled from 1 m macro height pages.
- F2: actual 20 cm 3D density section with exposed cap faces.

The section boundary is aligned to tile edges. Neighbour tiles own the crossing edges at the clip boundary, and the clip is retained in the tile cache for later dirty rebuilds. Unchanged geometry hashes keep their GPU buffers.

## Not implemented yet

- camera-frustum streaming of arbitrary fine tiles over the entire 4608 × 4608 m world;
- moving section plane and patterned cutaway shader;
- save/load streaming for region and edited density pages;
- bounded worker scheduler for general edits, cancellation and backpressure;
- byte-bounded CPU/GPU cache and LRU eviction;
- automated geometry/seam tests and full Release build.
