# RimClone Engine

C# prototype built on BRUTAL, Dear ImGui and Vulkan.

## Map

- 12 × 12 regions, each 192 × 192 m.
- Total surface: 2304 × 2304 m.
- Height: 50 m.
- Regional surface page: 1 m grid, decimetre values.
- Volumetric signed density: 0.20 m on X/Y/Z.
- Storage page: 16³ samples.
- Surface Nets render tile: 32³ cells.

The old canyon, mesa, basin, strata and underground passage layout is generated into the regional height pages and sampled as a 20 cm density field. Volume pages are allocated only when imported or edited.

An 8 m overview mesh currently draws the whole map. Close-up 20 cm render tiles can be loaded explicitly; camera-driven loading and the overview/detail transition are still pending.

## Colours

The initial rock, cut-hatching and background palette is copied from the previous viewer. All exposed terrain faces currently use one neutral rock colour.

## UI

- Resolution options are enumerated from the primary monitor's supported video modes.
- A stored resolution is checked at startup; unsupported settings fall back to the current desktop mode.
- Window resolution changes take effect after restart because swapchain recreation is not implemented.
- Cyrillic UI text uses a system TTF font (Segoe UI, Tahoma or Arial on Windows).
- The blue-grey ImGui theme is configured centrally in the UI theme class and applied globally to menus, windows, buttons and controls.

## Controls

- ESC — open the menu.
- Continue — return to the map.
- Settings — open settings.
- RMB + drag — rotate.
- Mouse wheel — zoom.

## Run

~~~powershell
dotnet run --project .\RimClone.Engine\RimClone.Engine.csproj -c Release
~~~
