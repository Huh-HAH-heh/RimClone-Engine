# RimClone Engine

C# terrain prototype built on BRUTAL, Dear ImGui and Vulkan.

## World and density

- 24 × 24 regions, each 192 × 192 m.
- Total surface: 4608 × 4608 m (21.23 km²).
- Vertical range: 50 m.
- Regional macro height pages: 1 m grid, decimetre values.
- Authoritative signed density: 0.20 m on X/Y/Z.
- Sparse edit/storage pages: 16³ samples.
- Surface Nets render tiles: 32³ cells (6.4 m).
- Full-world overview surface: 6 m vertex spacing.

The 1 m height pages now drive distinct landforms instead of leaving several prepared terrain functions unused: a stepped mesa and escarpments, a deep rimmed basin, a warped alpine ridge belt, rolling highlands and branching erosion channels. Fine height variation is stored at the macro page spacing; the 20 cm density sampler adds deterministic sub-metre variation near the zero surface without allocating another dense height atlas.

The 20 cm density sampler builds the actual solid/air volume, including the central lower and upper tunnels, chambers and connector. The F2 showcase also contains a true vertical rock escarpment with two cave levels, exposed cave mouths, branching galleries and a connecting shaft; these are carved from the same signed-density field.

## Views

- **F1 — map overview:** full 4608 × 4608 m strategic surface at 6 m mesh spacing.
- **F2 — 3D density:** a 128 × 50 × 25.6 m section through the real source density around the central tunnel system. Its cut faces expose internal passages and are tinted separately. The clip exists only in render snapshots and does not modify source data.

The F2 section is a focused volume inspection, not yet full-world 20 cm camera streaming. Camera-driven residency across the entire 4608 × 4608 m world remains future work.

## Camera

The camera controller is a separate project reference: `Camera.Core`. It contains no GLFW, Vulkan, ImGui or terrain dependency. It consumes semantic `CameraInput` and exposes `CameraState`; the engine-specific GLFW adapter only translates device events and configured bindings.

Default controls:

- Shift + RMB drag or Shift + MMB drag — orbit (two equivalent bindings).
- MMB drag without Shift — pan.
- WASD — camera-relative movement with smooth acceleration, braking and inertia (default speed 60 m/s).
- RMB + mouse wheel — adjust absolute WASD movement speed (1–2000 m/s).
- Mouse wheel without RMB — smooth zoom.
- Orbit, pitch, pan and zoom use damped motion; camera movement does not rebuild terrain meshes.
- F1/F2 switch between the map overview and the 3D density section.
- Auto-rotation is off by default.

Settings → Camera and controls lets the player click a movement-key field and press a replacement key. Duplicate movement keys are swapped rather than silently colliding. Primary and alternate orbit buttons/modifiers, pan button/modifier, and the speed modifier button are selectable. Escape cancels a key capture; E, F1 and F2 remain reserved for engine actions. Bindings and camera state are persisted in the user settings file. The same `Camera.Core` project can be referenced by a Raylib, Stride or another .NET application with a different input adapter.

## Diagnostics

Settings → Performance shows actual world and SDF sample dimensions, region/page counts, macro-height payload, virtual SDF sample count, theoretical dense-storage equivalents, actual edited blocks by channel, CPU mesh-cache payload and resident Vulkan vertex-buffer payload. Byte figures exclude allocator, dictionary and driver overhead. The SDF dense equivalents are not allocated arrays.

The overview mesh is indexed on the CPU but expanded into a GPU triangle-list vertex stream by the current Vulkan adapter. The 6 m overview spacing is a detail/memory compromise for the larger full-world mesh; check the live VRAM diagnostic on the target PC.

## Controls

- ESC — open the menu; close the settings window when it is open.
- Continue — return to the map.
- Settings — open settings.
- E — carve a test sphere in the active density section.

## Open and build

Open \`RimClone-Engine.sln\` from the repository root in Visual Studio. The solution contains both \`RimClone.Engine\` and the referenced \`Camera.Core\` project; do not open only the engine project when working in Visual Studio.

From PowerShell at the repository root:

~~~powershell
dotnet restore .\RimClone-Engine.sln
dotnet build .\RimClone-Engine.sln -c Release
dotnet run --project .\RimClone.Engine\RimClone.Engine.csproj -c Release
~~~
