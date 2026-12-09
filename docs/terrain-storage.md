# Terrain storage

## World layout

The map uses the previous project's 12 × 12 regional layout. Each region covers 192 × 192 metres, giving a 2304 × 2304 metre world with a 50 metre vertical range.

Each region owns a 192 × 192 surface-height page stored in decimetres and a directory of local 16³ volumetric pages. Density sampling stays at 0.20 m on X/Y/Z. The complete three-dimensional volume is not allocated up front: empty regions and untouched density are evaluated from the base field.

## Data per sample

- Density: signed short, scaled by 256. Positive is solid; negative is air.
- MaterialId: ushort.
- Flags: ushort for simulation/gameplay data.

Storage pages are dense 16 × 16 × 16 channels backed by BRUTAL.Collections NativeList<T>. The channels are allocated independently. A page is immutable after publication; an edit copies only affected pages and replaces their region directory entries.

## Ported source map

TerrainBaseSampler.GenerateSmooth recreates the earlier canyon floor, noise relief, mesa, rimmed basin and material bands. The 20 cm density sampler interpolates the regional height page and subtracts the old lower and upper cave passages, chambers and connector as signed-distance volumes. The old tunnel segment dimensions and floor constraints are retained.

This is a procedural reconstruction of the old generator, not a serialized copy of a previous runtime world. The old terrain used a 10 cm vertical layer unit in some data paths; the new volume remains standardized at 20 cm.

## Render path

- Region: 192 × 192 m.
- Storage page: 16³ samples (3.2 m).
- Render tile: 32³ cells (6.4 m).
- Mesher halo: two samples.
- A tile snapshot contains only storage-page references needed by that tile and its halo.
- Only explicitly resident tiles are sent through Surface Nets.
- An 8 m overview mesh currently displays the entire map. The camera-driven transition from this overview to 20 cm tiles is still to be connected.

An unchanged geometry hash keeps its GPU buffer. Base-rock and background colours are shader parameters, so changing them does not upload terrain buffers. Cut-hatching colour is stored for the section renderer, which is not connected yet.

## Not implemented yet

- camera-driven tile residency and overview-to-detail transitions;
- save/load streaming for region pages;
- active section/cutaway rendering and cut hatching;
- bounded worker scheduler;
- live Vulkan swapchain resize;
- automated geometry/seam tests and full Release build.
