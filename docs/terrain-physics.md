# Terrain physics — Stage 1

The terrain collision bridge uses the vendored `Brutal.Jolt` bindings and the existing Surface Nets extractor.

## Runtime

- Object layers: `StaticTerrain` (0) and `DynamicObject` (1).
- Gravity: (0, -9.81, 0).
- Fixed simulation step: 1/60 s, at most four catch-up steps per rendered frame.
- Static collision chunks: 16 × 16 × 16 m.
- Active window: 5 × 5 horizontal chunks around the camera target; vertical chunks span the current terrain height (100 m).
- One chunk is extracted and cooked at a time on a worker. Jolt body creation/removal and simulation happen on the frame thread.
- Brush commits dirty the intersecting physics chunks, including the mesher halo. Existing colliders remain until their replacement is ready.

## Debugging

Press **F5** to spawn a sphere and a box near the camera focus. The debug overlay projects their Jolt transforms as wire primitives and reports resident/active chunk counts.

## Current scope and limits

This is the first collision integration, not a full gameplay physics layer. Terrain colliders use the same 1 m source samples and Surface Nets topology as the current CPU mesher. The Sparse Brick rendering path and its shaders are unchanged. The active terrain window is bounded; moving outside it streams out old static bodies and queues new ones. Static chunk rebuilds are serialized to avoid saturating the CPU during brush edits or camera movement.
