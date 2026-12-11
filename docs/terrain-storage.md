# Terrain storage

## World layout

The world uses a 24 × 24 regional layout. Each region covers 192 × 192 metres, giving a 4608 × 4608 metre world (21.23 km²) with a 100 metre vertical range.

Each region owns a 192 × 192 page of macro surface heights stored in decimetres. Across 576 regions this is 21,233,664 height samples, or 42,467,328 bytes (40.50 MiB) of ushort payload. These pages are compact source data, not the final render mesh. The signed density lattice contains 265,974,728,181 virtual nodes at 0.20 m on X/Y/Z. A dense short density array would require about 495.42 GiB; storing density, material and flags densely would require about 1,486.25 GiB. None of those dense arrays is allocated: untouched density is evaluated from the compact height pages and procedural cave volumes.

## Data per sample

- Density: signed short, scaled by 256. Positive is solid; negative is air.
- MaterialId: ushort.
- Flags: ushort for simulation/gameplay data.

Storage pages are sparse 16 × 16 × 16 channels backed by BRUTAL.Collections NativeList<T>. The channels are allocated independently. A block contains 4,096 samples per allocated channel (8 KiB payload per channel). The world has 66,447,392 possible 16³ block addresses; only edited/imported blocks are allocated. A page is immutable after publication; an edit copies only affected pages and replaces their region directory entries.

Untouched density is evaluated by TerrainBaseSampler. Edited/imported samples override that base through sparse copy-on-write blocks.

## Tunnels and volumetric geometry

Macro terrain is generated from deterministic multi-scale noise fields with domain warping. The active height generator places a stepped mesa, a deep rimmed basin, a high central alpine massif with a folded crest and three fixed summits, rolling uplands and branching valley channels. The cave structure is also fixed: a lower through-gallery, side chambers, a middle branching gallery and cavern, an upper chamber level, two connecting shafts and a summit chimney. Smooth capsule and ellipsoid SDFs carve those passages from the solid mountain; the layout is not randomly scattered.

F1 and F2 are two views of the same world source. F1 displays the complete 4608 × 4608 m surface. F2 samples the signed density field at one selected Y height across the complete 4608 × 4608 m map. Positive density becomes the filled section surface; negative density, including cave voids intersecting that height, remains open. The requested height snaps to the 20 cm vertical lattice. The world density is not modified.

The full-world horizontal view currently samples X/Z at 6 m spacing. This keeps a 21.23 km² section practical, but narrow passages can be under-resolved. The 20 cm source pitch is retained; 20 cm horizontal section tiles around a zoomed camera are a separate streaming/refinement task.

## Runtime memory diagnostics

Settings → Performance reports the actual number of allocated edit blocks and the Density/Material/Flags channel counts and payload bytes separately. It also reports CPU packet-array payload and resident Vulkan vertex-buffer payload. These are data payload estimates; NativeList, dictionary, managed-object, VMA and driver metadata are not included. The panel explicitly distinguishes the theoretical dense SDF equivalent from the procedural source that is actually allocated.

## Render path

- Region: 192 × 192 m.
- Storage page: 16³ samples (3.2 m).
- Render tile: 32³ cells (6.4 m).
- Mesher halo: two samples.
- F1: complete world surface mesh sampled at 6 m spacing from 1 m macro height pages.
- F2: full-world horizontal density section sampled at 6 m in X/Z and snapped to 20 cm in Y.

The surface and section are built from one authoritative TerrainWorldData. They have separate persistent GPU buffers, selected by the current view. The horizontal slice is built on a background task and uploaded only when its source revision and requested height still match. Unchanged world-surface geometry retains its GPU buffer.

## Not implemented yet

- camera-driven 20 cm horizontal slice tiles and local refinement at close zoom;
- camera-frustum streaming of arbitrary fine 3D tiles over the entire 4608 × 4608 m world;
- indexed GPU draws for lower-memory full-world slice geometry;
- save/load streaming for region and edited density pages;
- bounded worker scheduler for general edits, cancellation and backpressure;
- byte-bounded CPU/GPU cache and LRU eviction;
- automated geometry/seam tests and full Release build.
