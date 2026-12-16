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

Each in-flight tile build carries a generation. If an edit touches that tile before the build finishes, its completed mesh is accepted as a temporary preview instead of being thrown away; the tile remains dirty and is queued immediately for the newest SDF revision. This keeps geometry visibly moving during a long stroke. Unchanged tiles and their VMA buffers remain resident. While LMB is held, the detail footprint stays pinned. If the hit moves outside it, the panel asks the user to release LMB; the overview is refreshed only when the detail window actually moves or is evicted.

The overview packet is marked dirty after an edit. Releasing LMB does not trigger a full-world rebuild while the pointer remains in the same detail window; the fine tiles keep accepting edits. When the detail window moves or the camera zooms out, a new overview is built asynchronously and the detailed window remains active until the replacement packet is uploaded. Editing pauses during that full overview build so the worker never reads the mutable block dictionary while it is being changed.

The local high-resolution footprint is 8 m cubic X/Y/Z tiles (X/Y/Z), centered on the current camera target or brush hit. Each tile is 8³ cells at 1 m, so a full active window is at most 27 tiles rather than the previous full-height stack of up to 144. The overview shader is clipped only inside this exact X/Z rectangle and Y interval; terrain above and below remains visible from the overview mesh.

## Current limits

- Brush sampling is on the source 1 m lattice; the adaptive non-uniform sampling system is not implemented yet.
- The local 8 m cubic X/Y/Z tile detail volume is the editable high-resolution surface. The far there is no active far-world overview mesh.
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

## Recent edit markers

The editor checkbox **Маркеры последних изменений** controls a derived overlay mesh. It retains the last 12 successful brush changes in the current run. Each marker has an orange radius ring, a yellow center pin and a cyan box around the exact changed sample bounds. Marker data is separate from the world SDF and is not saved with terrain.

Marker geometry is rebuilt only when a successful edit changes the marker list. During a continuous drag, GPU marker-buffer refresh is throttled to 4 Hz; the final marker state is uploaded immediately after releasing the brush. Turning the checkbox off removes the overlay buffer; turning it back on restores the current marker set.
