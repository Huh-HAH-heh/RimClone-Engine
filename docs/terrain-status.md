# Terrain status

**Status: partially ready as a foundation for continued world and gameplay development.**

The current branch has a working volumetric-terrain path rather than a finished terrain product.

## Implemented foundation

- One authoritative sparse 3D signed-distance field at a 1 m source pitch, with explicit editable samples stored in sparse 16³ pages.
- Adaptive 1/2/4/8 m surface extraction from that same source field.
- Camera-driven octree selection, local edit reselection, 2:1 balancing and Transvoxel transition geometry.
- Persistent Vulkan VMA mesh buffers, geometry-hash suppression and root-wise incremental publication.
- BRUTAL MeshOptimizer (Vertex Cache → Overdraw → Vertex Fetch → Meshlet build/bounds) runs in the LOD meshing workers; meshlets are partitioned per material/flag range and retained as compact per-chunk bounds metadata. The indexed Vulkan renderer remains the active fallback; GPU mesh shading and cluster culling are not enabled yet.
- Runtime brush editing on copy-on-write SDF forks, local edit reselection without the camera LOD throttle, horizontal shader clipping and terrain diagnostics.
- Background active-mesh preview is currently limited to topology-neutral Paint and is tagged by brush revision, source packet/hash, draw-list generation and resident-mesh generation. Geometry-changing previews are disabled because packet-local vertex displacement tears at shared boundaries; the committed SDF remesh publishes coherent geometry.
- A BRUTAL/Vulkan renderer with directional and ambient lighting, procedural sky and distance haze.

## Still required before calling it production-ready

- Build and run the engine and terrain regression harness on the target machine.
- Validate every Transvoxel face orientation, multi-face corner and cave/tunnel seam for cracks and manifold correctness.
- Measure brush-to-visible latency, selector tail latency, memory peaks and GPU frame time during camera movement and continuous edits.
- Add GPU meshlet payload buffers and a capability-gated VK_EXT_mesh_shader pipeline, with indexed-indirect fallback.
- Add GPU cluster frustum/backface/occlusion culling and hierarchical cluster LOD; meshlet partitioning alone does not reduce triangle count.
- Add reliable save/load for edited sparse source pages.
- Extend material authoring, surface detail and environment presentation.

The source field, adaptive surface path, editing, and renderer are now a usable development base. Geometry correctness across all edge cases, performance limits and persistence remain open engineering work, so the terrain should be described as **partially implemented and ready for further development**, not complete.
