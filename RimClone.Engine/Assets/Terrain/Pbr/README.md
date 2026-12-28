# Terrain PBR texture overrides

The Sparse Brick PBR renderer generates seven fallback layers at startup. Optional PNG overrides are read from the application's output directory:

\`Assets/Terrain/Pbr/\`

For each material layer \`0..6\`, place any of these files:

- \`albedo_{id}.png\` — base colour, interpreted as sRGB.
- \`normal_{id}.png\` — tangent-space normal map, linear RGB, +Z pointing out of the tile.
- \`surface_{id}.png\` — linear data map: R = roughness, G = ambient occlusion, B = metallic.

Files are loaded as RGBA and resized to 512×512 when necessary. A missing or invalid channel falls back to the procedural generator for that channel. The renderer builds a full 10-level mip chain on the CPU; Albedo mip filtering is performed in linear light and encoded back to sRGB, while normal mips are renormalized.

Layer assignment:

| Layer | Material |
|---:|---|
| 0 | Neutral fallback |
| 1 | Snow / ice |
| 2 | Sand / soil |
| 3 | Rock |
| 4 | Oxidized ore |
| 5 | Gold ore |
| 6 | Crystal / special brush material |

The Vulkan uploader consumes a mip-major, then layer-major RGBA payload for each array. A KTX2 loader can feed the same payload contract without changing descriptor bindings, image views, or shaders; this version currently ships the PNG override path only.
