# Terrain physics — SparseBrick / Jolt

## Runtime

- Physics backend: Brutal.Jolt.
- Source field: the same Q8 4 m SparseBrick SDF samples, sentinel-page semantics and trilinear interpolation consumed by the Vulkan terrain renderer.
- Static collider chunks: 16 × 16 × 16 m.
- Collision tessellation: 2 m micro-grid (8 × 8 × 8 cells per full chunk). This is the Jolt mesh tessellation step, not the source SDF spacing.
- The 2 m grid is a performance trade-off: it reduces triangle generation/cooking cost but cannot encode every sub-cell feature or guarantee centimeter-level geometric agreement. Check measured error through `PHYSICS_SDF_ALIGNMENT_CHECK`.
- Sampling includes both chunk boundary planes (0 and 16 m) and the positive 4 m interpolation halo.
- Camera residency: 5 × 5 horizontal chunk columns.
- Dynamic residency: before every Jolt update, each active Dynamic rigid body synchronously ensures the 3 × 3 × 3 neighborhood around its current position and another 3 × 3 × 3 neighborhood around `position + linearVelocity × 0.2 s`.
- Dynamic test-body, blueprint-body and CubeGrid spawn paths prepare this terrain coverage before body creation. Static-to-dynamic transitions prepare coverage too.
- Empty chunks are cached by source version, so air-only chunks are not cooked repeatedly while a body remains active.
- Brush commits synchronously rebuild active/resident chunks intersecting the edit bounds plus the 4 m halo.
- Gravity: (0, -9.81, 0); fixed step: 1/60 s, up to four catch-up substeps per frame.

## Diagnostics

- **B** spawns the ground-check cube after synchronous terrain prewarming. Its trace reports `terrainSdfY`, clearance, sleep state and vertical velocity.
- **F6** and the HUD checkbox toggle the cached Jolt terrain wireframe. Drawing does not regenerate collider meshes.
- **B** and **F6** run a terrain-only vertical Jolt `CastRay` and log `PHYSICS_SDF_ALIGNMENT_CHECK` with `visualSdfY`, `joltPhysicsY`, `deltaY`, and triangle count.
- `[SIM] BODY_FELL_THROUGH_TERRAIN` is emitted once per fall episode when a dynamic body's Y is more than 5 m below the nearest sampled SDF surface; it includes `residentChunksAroundBody`.
- `PHYSICS_BODY_TERRAIN_COVERAGE` reports synchronous pre-step coverage work; `PHYSICS_BODY_TERRAIN_RESIDENCY_FAILED` identifies bodies whose required colliders could not be built.
- If coverage cannot be guaranteed, the Jolt simulation step is skipped for that frame rather than advancing an unsupported dynamic body.

## Limits

The 2 m collision mesh approximates the 4 m trilinear SDF. The SparseBrick renderer remains the SDF authority; the Jolt mesh is a planar collision representation. Validate the measured `deltaY` before changing any collision tolerance. This is not a continuous SDF collision backend.
