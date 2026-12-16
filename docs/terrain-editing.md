# Terrain editing

## Interaction

- Press **F4** or click **Редактор** to open the separate collapsible editor window.
- Enable **Активировать кисть**.
- Choose a brush and set radius / strength.
- A short **LMB click** applies one complete stroke immediately; holding LMB continues at 30 strokes per second. Clicks made while the local detail tiles are still building are queued for up to 15 seconds instead of being lost. A click with no ray hit expires quickly and reports the reason in the editor panel/log.
- The ray uses the inverse of the same yaw/pitch projection as the terrain shader and trilinearly samples the 1 m SDF.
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

Each in-flight tile build carries a generation. If an edit touches that tile before the build finishes, the stale result is discarded and the tile remains dirty for rebuilding at the newest SDF revision. Unchanged tiles and their VMA buffers remain resident. Workers read immutable snapshots and never traverse the mutable block dictionary.

The active surface uses 8 × 8 × 8 source-cell cubes (8 m per side) across all three axes. Horizontal X/Z subdivision is equal to vertical Y subdivision, so camera-frustum filtering can reject small horizontal regions without forcing an entire column to build. Edited 16 m storage pages are mapped to every overlapping render tile plus the two-sample mesher halo.

## Current limits

- Brush sampling is on the source 1 m lattice.
- The adaptive hierarchy can group smooth cells, but its minimum supported cell width is 1 m.
- The active renderer does not use a separate far-world overview mesh.
- Edits currently modify the in-memory sparse world. World serialization / save-game persistence is not yet implemented.
- The paint tool writes and renders material IDs 1–3 with distinct tints. It does not yet support texture layers or material blending.

## Diagnostics

Every launch creates a separate session folder under `RimClone.Engine/logs/<UTC timestamp>/`. The asynchronous writer keeps subsystem files separate:

- `terrain-editor.log`: tool selection, activation, stroke begin/end, hit coordinates and applied stroke bounds.
- `terrain-raycast.log`: cursor/viewport, camera origin, normalized ray direction, hit distance, sample count and raycast time.
- `terrain-world.log`: SDF/material sample counts, changed samples, modified blocks and edit time.
- `terrain-meshing.log`: tile generations, stale result rejection, per-tile/batch build times and queue publication.
- `terrain-gpu.log`: unchanged-buffer skips, uploads/removals, bytes, replacement fence waits and frame fence stalls.
- `camera-input.log`: MMB down/up/capture state, raw pan pixel vector, projected world-space pan vector and resulting camera target movement.
- `engine.log`: startup and shutdown.

The logs are written by one asynchronous background consumer; the rendering thread does not open or flush files for each event.

## Recent edit markers

The editor checkbox **Маркеры последних изменений** controls a derived overlay mesh. It retains the last 12 successful brush changes in the current run. Each marker has an orange radius ring, a yellow center pin and a cyan box around the exact changed sample bounds. Marker data is separate from the world SDF and is not saved with terrain.

Marker geometry is rebuilt only when a successful edit changes the marker list. During a continuous drag, GPU marker-buffer refresh is throttled to 4 Hz; the final marker state is uploaded immediately after releasing the brush. Turning the checkbox off removes the overlay buffer; turning it back on restores the current marker set.
