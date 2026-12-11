# RimClone Engine

C# terrain prototype built on BRUTAL, Dear ImGui and Vulkan.

## World and density

- 24 × 24 regions, each 192 × 192 m.
- Total surface: 4608 × 4608 m (21.23 km²).
- Vertical range: 100 m.
- Regional macro height pages: 1 m grid, decimetre values.
- Authoritative signed density: 0.20 m on X/Y/Z.
- Sparse edit/storage pages: 16³ samples.
- Surface Nets render tiles: 32³ cells (6.4 m).
- Full-world overview surface: 6 m vertex spacing.

The 1 m height pages build a coherent highland region: a central alpine massif with a folded main crest and three placed summits, a stepped mesa, a deep rimmed basin, rolling uplands and branching erosion valleys. The large shapes have authored positions and proportions; deterministic domain-warped noise only adds surface variation. The main massif rises to roughly 85–95 m within the 100 m source range.

The 20 cm density field contains a deliberately laid out cave system rather than randomly scattered holes: a lower through-gallery connecting both flanks, a middle branching gallery, an upper chamber level, side halls and two inter-level shafts. A narrow chimney reaches the summit. Smooth capsule and ellipsoid SDFs carve these voids directly from the same solid field used by the terrain surface.

## Views

- **F1 — map overview:** full 4608 × 4608 m strategic surface at 6 m mesh spacing.
- **F2 — 3D density:** a 128 × 100 × 25.6 m section through the central highland massif and its three-level cave network. Its cut faces expose internal passages and are tinted separately. The fixed F2 volume clip exists only in render snapshots and does not modify source data.
- **GPU section plane:** Settings → Terrain exposes a movable plane with height, tilt and azimuth. During movement, the fragment shader discards the removed half-space using push constants; the SDF and resident tile meshes are untouched.
- **Section cap:** the separate Build / refresh cap action intersects the already loaded F2 CPU triangles, welds closed contours and tessellates them with an even-odd scanline fill so cave holes remain open. It runs on a background task and uses one separate GPU buffer. It does not perform another SDF/Surface Nets pass. A terrain edit invalidates the cap; a moved plane hides a cap built for another plane.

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

Settings → Performance shows actual world and SDF sample dimensions, region/page counts, macro-height payload, virtual SDF sample count, theoretical dense-storage equivalents, actual edited blocks by channel, CPU mesh-cache payload, resident Vulkan vertex-buffer payload and the separate section-cap buffer payload. Byte figures exclude allocator, dictionary and driver overhead. The SDF dense equivalents are not allocated arrays.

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
