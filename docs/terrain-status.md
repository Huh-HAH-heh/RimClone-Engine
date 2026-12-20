# Terrain status

**Status: partially ready as a foundation for continued world and gameplay development.**

The current branch has a working volumetric-terrain path rather than a finished terrain product.

## Implemented foundation

- One authoritative sparse 3D signed-distance field at a 1 m source pitch, with explicit editable samples stored in sparse 16³ pages.
- Adaptive 1/2/4/8 m surface extraction from that same source field.
- Camera-driven octree selection, local edit reselection, 2:1 balancing and Transvoxel transition geometry.
- Persistent Vulkan VMA mesh buffers, geometry-hash suppression and root-wise incremental publication.
- BRUTAL MeshOptimizer (Vertex Cache → Overdraw → Vertex Fetch) runs in the LOD meshing workers; the render thread consumes prepared CPU vertex/index buffers and performs bounded VMA publication.
- Runtime brush editing on copy-on-write SDF forks, local edit reselection without the camera LOD throttle, horizontal shader clipping and terrain diagnostics.
- Temporary active-mesh deformation previews run on a background task, are tagged by brush revision, source packet/hash, draw-list generation and resident-mesh generation, and publish at most eight replacements per frame. Committed SDF geometry replaces the preview after remeshing.
- A BRUTAL/Vulkan renderer with directional and ambient lighting, procedural sky and distance haze.

## Still required before calling it production-ready

- Build and run the engine and terrain regression harness on the target machine.
- Validate every Transvoxel face orientation, multi-face corner and cave/tunnel seam for cracks and manifold correctness.
- Measure brush-to-visible latency, selector tail latency, memory peaks and GPU frame time during camera movement and continuous edits.
- Add reliable save/load for edited sparse source pages.
- Extend material authoring, surface detail and environment presentation.

The source field, adaptive surface path, editing, and renderer are now a usable development base. Geometry correctness across all edge cases, performance limits and persistence remain open engineering work, so the terrain should be described as **partially implemented and ready for further development**, not complete.
