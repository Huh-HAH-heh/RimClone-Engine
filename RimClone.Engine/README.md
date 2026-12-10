# RimClone Engine

C# terrain prototype built on BRUTAL, Dear ImGui and Vulkan.

## World and density

- 12 × 12 regions, each 192 × 192 m.
- Total surface: 2304 × 2304 m.
- Vertical range: 50 m.
- Regional macro height pages: 1 m grid, decimetre values.
- Authoritative signed density: 0.20 m on X/Y/Z.
- Sparse edit/storage pages: 16³ samples.
- Surface Nets render tiles: 32³ cells.

The 1 m regional height pages contain multi-scale, domain-warped highlands, ridges, rolling hills and branching erosion valleys. Repeated parallel canyon bands are not used. The 20 cm density sampler builds the actual solid/air volume, including the central lower and upper tunnels, chambers and connector. Sub-metre relief is added procedurally near the zero surface without storing another dense height atlas.

## Views

- **F1 — map overview:** coarse 8 m full-world surface for strategic context.
- **F2 — 3D density:** a 128 × 50 × 25.6 m section through the real source density around the central tunnel system. Its cut faces expose internal passages and are tinted separately. The clip exists only in render snapshots and does not modify source data.

The F2 section is a focused volume inspection, not yet full-world 20 cm camera streaming. Camera-driven residency across the entire 2304 × 2304 m world remains future work.

## Camera

- RMB drag — orbit.
- Shift + RMB drag or MMB drag — pan.
- WASD or arrow keys — pan with acceleration and inertial deceleration.
- Shift — faster movement.
- Mouse at the viewport edge — edge scrolling.
- Mouse wheel — damped zoom anchored approximately under the cursor.
- Orbit, target following, pan and zoom use frame-rate-independent smoothing.
- Auto-rotation is off by default.
- F1/F2 switch between the map overview and the 3D density section.

Camera target, pitch, azimuth and zoom are saved with the other settings.

## Diagnostics

Settings → Performance shows region/page counts, macro-height payload, virtual SDF sample count, theoretical dense-storage equivalents, actual edited blocks by channel, CPU mesh-cache payload and resident Vulkan vertex-buffer payload. Byte figures exclude allocator, dictionary and driver overhead. The SDF dense equivalents are not allocated arrays.

## Controls

- ESC — open the menu.
- Continue — return to the map.
- Settings — open settings.
- E — carve a test sphere in the active density section.

## Run

~~~powershell
dotnet run --project .\RimClone.Engine\RimClone.Engine.csproj -c Release
~~~
