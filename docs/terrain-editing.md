# Terrain editing

## Interaction

- Press **F4** or click **Редактор** to open the separate collapsible editor window.
- Enable **Активировать кисть**.
- Choose a brush and set radius / strength.
- Hold **LMB** over the world to apply strokes. The ray is cast using the same camera projection as the terrain renderer.
- The editor can be collapsed while retaining the active brush.

## Polymorphic brush model

Every tool implements `ITerrainBrush`. The UI selects an implementation from `TerrainBrushCatalog`; the controller does not branch on individual brush kinds.

Available brushes:

- `RaiseTerrainBrush` / `LowerTerrainBrush`: offset the signed density using a smooth radial falloff.
- `CarveTerrainBrush` / `FillTerrainBrush`: progressively apply sphere subtraction / union to the existing SDF.
- `SmoothTerrainBrush`: blend density with the six adjacent samples.
- `FlattenTerrainBrush`: blend toward a horizontal SDF plane passing through the hit point.
- `PaintTerrainBrush`: writes a material ID only to solid samples.

Density operations are small value types implementing `ITerrainDensityOperation`. `TerrainWorldData.ApplyDensityBrush<T>` owns the shared sample bounds, falloff, sparse block copy-on-write and single world revision increment for a stroke. This keeps the brushes polymorphic without allocating a delegate or duplicating the storage traversal.

## Geometry refresh

A brush returns the exact changed sample bounds. `TerrainWorldScene` expands them by the mesher halo and invalidates only intersecting active render tiles.

Each in-flight tile build carries a generation. If an edit touches that tile before the build finishes, the stale packet is discarded and only that tile is built again. Unchanged tiles and their VMA buffers remain resident. While LMB is held, the 3 × 3 detail footprint stays pinned. If the hit moves outside it, the panel asks the user to release LMB; the overview is refreshed before the detail window follows the new hit position.

The overview packet is marked dirty after an edit. While the high-detail window is active, the old overview remains underneath the clipped local mesh. After zooming out, a new overview is built asynchronously and the detailed window remains active until the replacement packet is uploaded. Editing pauses during this full overview build so the worker never reads the mutable block dictionary while it is being changed.

## Current limits

- Brush sampling is on the source 20 cm lattice; the adaptive non-uniform sampling system is not implemented yet.
- The local 3 × 3 X/Z detail window is the editable high-resolution surface. The far overview remains 6 m.
- Edits currently modify the in-memory sparse world. World serialization / save-game persistence is not yet implemented.
- The paint tool writes and renders material IDs 1–3 with distinct tints. It does not yet support texture layers or material blending.
