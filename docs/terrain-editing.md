# Terrain editing

## Interaction

- Press **F4** or click **Редактор** to open the separate collapsible editor window.
- Enable **Активировать кисть**.
- Choose a brush and set radius / strength.
- Hold **LMB** over the world to apply strokes. The ray uses the inverse of the same yaw/pitch projection as the terrain shader and trilinearly samples the 20 cm SDF.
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

Each in-flight tile build carries a generation. If an edit touches that tile before the build finishes, its completed mesh is accepted as a temporary preview instead of being thrown away; the tile remains dirty and is queued immediately for the newest SDF revision. This keeps geometry visibly moving during a long stroke. Unchanged tiles and their VMA buffers remain resident. While LMB is held, the detail footprint stays pinned. If the hit moves outside it, the panel asks the user to release LMB; the overview is refreshed only when the detail window actually moves or is evicted.

The overview packet is marked dirty after an edit. Releasing LMB does not trigger a full-world rebuild while the pointer remains in the same detail window; the fine tiles keep accepting edits. When the detail window moves or the camera zooms out, a new overview is built asynchronously and the detailed window remains active until the replacement packet is uploaded. Editing pauses during that full overview build so the worker never reads the mutable block dictionary while it is being changed.

The local high-resolution footprint is 3 × 3 × up to 3 tiles (X/Y/Z), centered on the current camera target or brush hit. Each tile is 32³ cells at 20 cm, so a full active window is at most 27 tiles rather than the previous full-height stack of up to 144. The overview shader is clipped only inside this exact X/Z rectangle and Y interval; terrain above and below remains visible from the overview mesh.

## Current limits

- Brush sampling is on the source 20 cm lattice; the adaptive non-uniform sampling system is not implemented yet.
- The local 3 × 3 × up to 3 tile detail volume is the editable high-resolution surface. The far overview remains 6 m.
- Edits currently modify the in-memory sparse world. World serialization / save-game persistence is not yet implemented.
- The paint tool writes and renders material IDs 1–3 with distinct tints. It does not yet support texture layers or material blending.


## Diagnostics

Every launch creates a separate session folder under `RimClone.Engine/logs/<UTC timestamp>/`. The asynchronous writer keeps subsystem files separate:

- `terrain-editor.log`: tool selection, activation, stroke begin/end, hit coordinates and applied stroke bounds.
- `terrain-raycast.log`: cursor/viewport, camera origin, normalized ray direction, hit distance, sample count and raycast time.
- `terrain-world.log`: SDF/material sample counts, changed samples, modified blocks and edit time.
- `terrain-meshing.log`: tile generations, stale preview acceptance, per-tile/batch build times and overview rebuilds.
- `terrain-gpu.log`: unchanged-buffer skips, uploads/removals, bytes, replacement fence waits and frame fence stalls.
- `camera-input.log`: MMB down/up/capture state, raw pan pixel vector, projected world-space pan vector and resulting camera target movement.
- `engine.log`: startup and shutdown.

The logs are written by one asynchronous background consumer; the rendering thread does not open or flush files for each event.