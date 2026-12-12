# Adaptive source hierarchy: first CPU stage

This is the first implementation slice of the adaptive terrain plan. It is deliberately separate from the Vulkan render path. The existing 6 m overview and 20 cm detail path remain active until an adaptive extractor can replace them without holes or topology loss.

## What is implemented

- TerrainSourceNodeKey identifies a power-of-two node in source sample coordinates.
- TerrainSourceHierarchy builds a bounded sparse octree only for a requested 3D sample region. Node addresses are aligned to the global source lattice so overlapping queries can reuse hierarchy keys.
- TerrainFieldBounds uses conservative global bounds from the current source formula. TerrainLandform clamps its height to 1–99 m; the optional near-surface Perlin term changes density by no more than 0.12 m.
- Proven-solid nodes are pruned only below the global minimum terrain height and only when no known cave volume or edited storage page can intersect them.
- Proven-air nodes are pruned only above the global maximum terrain height and when no edited page can override them. Caves only remove solid, and the cliff's vertical extent ends below this upper band.
- Known cave and cliff envelopes are exposed as conservative AABBs. They can force refinement even if node corner samples would all have the same sign.
- Edited sparse pages force uncertainty. This keeps detached solids and other edits from being hidden by procedural-only bounds.
- The node budget never discards pending terrain. A node that cannot split is retained with an explicit NodeBudget reason.
- The tree records source revision, leaf classification counts, budget fallback count and the finest reached level.

The sparse hierarchy is a derived index over TerrainWorldData. It is not another owner of density, materials or flags. It currently builds synchronously on the world-owning thread because TerrainWorldData's dictionary is not safe to read concurrently with edits.

## What is not implemented yet

The current procedural landform does not expose a proven local height/slope bound for its warped Perlin and piecewise mask composition. Therefore most nodes in the terrain's vertical surface band remain SurfaceCandidate or Uncertain. The classifier intentionally does not use eight corners or finite differences to prove empty space.

This stage does not yet:
- select resolution from camera projection or pixel error;
- generate mixed-resolution geometry;
- stitch neighbouring levels or guarantee 2:1 balance;
- replace Surface Nets or the existing overview/detail renderer;
- add a persistent cache or per-node edit invalidation;
- schedule background work or upload hierarchy data to Vulkan.

Those are later stages. The next correctness gate is a safe local bound for the landform, followed by screen-space selection and an adaptive surface extractor.

## CPU validation harness

Run from the repository root:

~~~powershell
dotnet run --project .\RimClone.Engine.Terrain.Tests\RimClone.Engine.Terrain.Tests.csproj -c Release
~~~

The harness checks global solid/air proofs, subdivision of the unbounded surface band, explicit budget fallback, lower tunnel and cliff feature detection, and edited detached geometry that crosses a 16³ storage-page boundary. It also builds bounded reference Surface Nets packets for the procedural surface, lower tunnel and detached solid, and prints vertices, triangles, elapsed time and current-thread allocations.

The harness is a deterministic CPU console program and adds no test framework dependency. The renderer is not modified by this stage.
