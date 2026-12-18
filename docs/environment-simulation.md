# Regional environment and weather simulation

**Scope:** the finite 4,608 × 4,608 m region used by `TerrainWorldData`.  
**World axes:** +X east, +Y up, +Z north.  
**Status:** simulation UTC, solar position and world-space solar lighting are connected. Weather is currently a regional state/forcing field, not a physical weather solver.

## 1. Ownership and coordinates

The environment is independent of the terrain mesher and camera:

- `EnvironmentClock` owns UTC simulation time and a configurable time multiplier.
- `SolarModel` evaluates the sun direction from UTC, latitude and longitude.
- `RegionalWeatherField` stores a 64 m horizontal state grid (72 × 72 cells over 4.608 km).
- `EnvironmentSimulation` samples one immutable-by-convention frame value for the renderer.

World-space direction is always east/up/north. Camera rotation affects only projection; it must not rotate the sun or weather fields. When the simulated region grows enough for float precision to matter, keep global position/time in double precision and subtract a camera/region origin before converting render coordinates to float.

Rendering consumes an environment snapshot. It does not run wind integration or mutate regional weather arrays. The next weather solver should publish complete double-buffered generations from a persistent background worker.

## 2. Solar model

The initial solar model uses the fractional-year equation-of-time and solar-declination approximation to derive solar hour angle, elevation and azimuth. It produces a normalized world-space direction, warm/cool sun colour, direct-light estimate and daylight blend.

The renderer now consumes this same vector for both terrain lighting and the sky sun disc. The sun is therefore tied to UTC and geographic input, not to an arbitrary hardcoded shader direction or camera orientation.

Latitude/longitude defaults are development placeholders and must be set for the actual simulated region. The current direct-light attenuation is intentionally approximate, not a full radiative-transfer model.

## 3. Weather state contract

The first spatial state grid stores:

- east/north wind velocity (m/s);
- air temperature (°C);
- relative humidity (0–1);
- pressure (hPa);
- cloud coverage (0–1);
- cloud base/top (m);
- precipitation rate (mm/h).

At 64 m horizontal spacing the current 4.608 km region is represented by 72 × 72 samples. This is a mesoscale regional state map and data contract, not a cloud voxel grid. Sampling is bilinear in world X/Z.

The grid is initially filled from regional forcing values. It currently has no wind advection, pressure solver, moisture conservation, condensation, precipitation generation or cloud evolution. The renderer only uses cloud coverage for a provisional direct-light attenuation; it does not render volumetric clouds yet.

## 4. Recommended weather solver

A closed 4.6 km domain cannot create credible synoptic weather on its own. Give the region boundary forcing (background wind, pressure gradient, temperature and humidity), then evolve the local deviations driven by terrain and surface heating.

Recommended stages:

1. Coarse 128–256 m background forcing for pressure, temperature, moisture and incoming flow.
2. Near-surface 16–32 m horizontal flow field with multiple vertical layers where slope, valleys and obstacles matter.
3. Semi-Lagrangian advection of velocity, temperature, vapour and cloud liquid on double-buffered arrays.
4. Pressure-gradient acceleration, terrain-dependent friction and a divergence-reduction/projection step.
5. Thermal buoyancy, saturation, condensation and a conserved moisture budget; precipitation removes water from the column.
6. Publish wind, temperature, humidity, cloud-water and precipitation snapshots as immutable generations.

The weather simulation runs at a fixed step separate from render FPS. It must not wait for rendering and must not use a busy-wait scheduler from the frame thread. Use a bounded channel for configuration/input commands and a single writer for output snapshots.

## 5. Rendering path for sky and clouds

The current path is a forward render pass writing directly to the swapchain. It has no sampleable scene depth or temporal history. That is enough for solar lighting and the sky gradient, but not sufficient for stable volumetric clouds.

Before adding clouds, introduce:

- offscreen HDR scene colour plus sampleable depth;
- weather-map texture with coverage, cloud base/top and moisture;
- reusable 3D base/detail noise textures;
- half-resolution cloud raymarch clipped to scene depth;
- Beer–Lambert transmittance and a Henyey–Greenstein phase approximation;
- history ping-pong, temporal reprojection and depth-aware upsampling;
- a low-frequency world-space cloud-shadow field.

Keep cloud density and wind motion in world coordinates. Camera movement only reprojects the same atmospheric volume. Start with low-frequency fields and temporal stability, not a full-resolution high-step raymarch.

## 6. BRUTAL components found and intended use

BRUTAL is a low-level framework rather than a ready-made scene renderer. Its official README says it does not ship a scene graph or renderer. The useful modules are:

| BRUTAL package | Intended use |
| --- | --- |
| `Brutal.Vulkan`, `Vulkan.Abstractions` | render passes, image views, samplers, descriptor sets and command recording |
| `Brutal.Vulkan.Vma` | persistent GPU image/buffer allocation |
| `Brutal.ShaderC` | current GLSL-to-SPIR-V path; keep it for now |
| `Brutal.Slang` | later shared shader modules/entry points if the shader suite grows; no migration for novelty |
| `Brutal.Texture`, `Texture.Abstractions` | image formats, CPU texture memory and staging/upload region packing |
| `Brutal.Ktx`, `Brutal.Gli` | KTX2 mip/cubemap and DDS assets |
| `Brutal.Vulkan.Abstractions.StagingPool` | pooled staging buffers and command buffers for texture/weather-map uploads |
| `Brutal.Render.Mesh`, `Brutal.Collections.NativeStrideList` | procedural mesh generation and native attribute storage; not a complete renderer |
| `Brutal.ImGui`, `Brutal.ImPlot` | controls and time-series/field diagnostics |
| `Brutal.RenderDoc` | GPU frame capture when investigating camera-rotation, depth and temporal artifacts |

The official samples include ShaderC and Slang compilation, KTX/GenericTexture handling, VMA staging and a minimal Vulkan triangle. The glTF viewer sample is explicitly OpenGL and ignores lights, textures and materials; it is not a ready weather renderer.

BRUTAL's `JobScheduler.Wait()` is documented as a busy wait and the job queue uses locks. It can serve finite batch tasks, but it is not suitable for a per-frame weather hand-off under this project's constraints. Use a persistent channel-based worker and publish immutable snapshots.

## 7. Implemented versus pending

Implemented now:
- simulation UTC and configurable time multiplier;
- approximate sun position from date/time and geographic input;
- world-space sunlight shared by terrain and sky;
- a spatial weather field with wind, temperature, pressure, humidity, cloud layer and precipitation values;
- an explicit renderer/simulation contract and status documentation.

Still pending:
- actual wind/pressure/moisture solver;
- terrain-coupled local airflow and thermal lift;
- condensation and precipitation physics;
- volumetric clouds, cloud shadows and sampleable scene depth;
- temporal reprojection for stable cloud rendering;
- local build and runtime verification of this integration.
