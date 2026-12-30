# Optional glTF model assets

Place optional, static glTF assets in this directory. The model catalog scans these
exact filenames (it prefers .glb, and accepts .gltf as a fallback):

| File | Usage | Normalized local bounds / pivot |
|---|---|---|
| npc.glb | Worker NPC | 1.8 m tall; X/Z centered; pivot at the soles (Y=min) |
| block_armor.glb | Hull / armor block | Longest bounds dimension is 2.0 m; bounds centered at the cube pivot |
| block_thruster.glb | Directional thruster block | Longest bounds dimension is 2.0 m; bounds centered |
| block_reactor.glb | Reactor block | Longest bounds dimension is 2.0 m; bounds centered |
| block_storage.glb | Storage block | Longest bounds dimension is 2.0 m; bounds centered |

The models may come from any legally usable glTF source, including free asset packs
such as Kenney Space Kit or Mini Characters. Keep each asset self-contained: external
textures/buffers referenced by a .gltf must also be copied beside it. A .glb is
usually the easiest single-file option.

At startup, ModelAssetCatalog:
1. loads the scene through SharpGLTF;
2. walks mesh-bearing scene nodes and applies each node's accumulated world transform;
3. expands triangle primitives into position/normal vertices (generating flat normals
   when the source has no normal accessor);
4. calculates a bounding box and applies the meter-based scale and pivot normalization
   listed above;
5. retains one immutable CPU mesh asset, which the Vulkan entity renderer appends once
   to its persistent geometry SSBO and then reuses for instanced draws.

Imported geometry is not re-uploaded each frame. The current importer renders static
triangle geometry; it does not evaluate a glTF skeleton/animation track. If a file is
missing, invalid, or contains no triangles, the relevant procedural primitive/NPC
fallback remains active. Imported block assets are optional and do not affect Jolt's
2 m compound collision boxes. For directional `block_thruster.glb` assets, orient the nozzle axis along local +Z; the grid applies the Facing rotation for each engine direction.
