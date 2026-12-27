# Terrain volume renderer benchmark

This is a comparison stand built on the actual procedural terrain source in `main`.
It does not replace the normal engine path. The existing mesh renderer remains the
baseline and can be selected at any time.

## Backends

- **Main mesh:** the existing CPU-driven camera LOD, Transvoxel mesh build,
  persistent VMA mesh buffers and triangle rasterization from `main`.
- **Sparse Brick:** a Vulkan-only read path using the same 1 m signed-distance
  samples stored in 8³ bricks, a direct page table and material/flag sidecar. The
  fullscreen fragment shader ray-marches the sparse page-table representation.
- **NanoVDB:** the same source samples and page set converted to one raw,
  uncompressed Float LevelSet grid. Vulkan fragment shaders use the official
  PNanoVDB accessors to sample it. The material/flag sidecar stays identical to
  Sparse Brick so that only the SDF representation and its addressing differ.

Both volume modes share camera rays, bounds, ray-march iteration, trilinear
SDF interpolation, hit refinement, normal estimation and shading. This is a
storage/access benchmark, not a comparison between different meshing algorithms.

## Data captured

The stand captures an immutable source revision from `TerrainWorldData`. It uses
the existing 1 m density source and the current procedural vertical-tile selection
to choose pages. Each selected page contains 8³ voxels, matching the main renderer's
8 m render tile and NanoVDB's 8³ leaf shape.

The test window is **1536 × 1024 × 100 m**, centered on the landscape. It includes
the central massif and the principal through-cave gallery. The source world remains
4608 × 4608 × 100 m; this initial stand does not load all of it into one volume.

Density is converted from main's positive-inside convention to NanoVDB's
negative-inside LevelSet convention. Samples are clamped to an 8 m narrow band and
stored in the shared snapshot as signed 16-bit Q8 values, matching main's existing
1/256 m density quantization. Sparse Brick reads those packed values directly;
the converter expands the exact same Q8 samples into NanoVDB FloatGrid values.
Material ID and flags are packed into the same sidecar buffer for both volume
backends. A one-page halo is selected in all three axes for interpolation and
finite-difference normals at brick boundaries.

The capture is immutable. Editing is paused while its page list and source
snapshot are being captured and while either volume backend is selected. The normal
camera and Main Mesh LOD continue to update whenever Main Mesh is the active backend.
Selecting **Main Mesh** in Настройки → Стенды рендеринга releases the optional volume
GPU resources, discards the old immutable snapshot after any active converter finishes,
and restores terrain editing. Selecting a volume backend again captures a fresh source
revision, so edits made after returning to Main Mesh are included.

## Build the NanoVDB converter

Sparse Brick does not require CMake or C++ tools. To enable NanoVDB, build the small
converter once. It uses the header-only NanoVDB tree builder from an OpenVDB source
checkout; no CUDA or OpenVDB libraries are linked.

PowerShell:

```powershell
git clone https://github.com/AcademySoftwareFoundation/openvdb.git C:\src\openvdb
git -C C:\src\openvdb checkout d59cb0cbb4cc48a363d21892ed2ff0f216bdc4af

cmake -S tools/nanovdb-terrain-builder -B out/nanovdb-terrain-builder -DNANOVDB_ROOT="C:/src/openvdb/nanovdb"

cmake --build out/nanovdb-terrain-builder --config Release
```

Requirements:

- CMake 3.20 or newer.
- A C++17 compiler (Visual Studio 2022 with the Desktop development with C++ workload is suitable).
- NanoVDB headers from the OpenVDB checkout.

The runtime looks for:

`out/nanovdb-terrain-builder/Release/nanovdb-terrain-builder.exe`

## Run

```powershell
dotnet run --project .\RimClone.Engine
```

No environment variables or pre-generated files are required.

1. Launch normally. The existing main mesh renderer remains active.
2. Open **Settings → Стенды рендеринга** and select **Sparse Brick**. This captures the current landscape revision and initializes the backend. The capture and conversion are performed off the frame loop; the existing mesh remains visible during preparation.
3. Select **NanoVDB** in the same section. If a snapshot has not yet been created, it is captured and the converter starts automatically. The renderer switches to NanoVDB as soon as conversion, upload and pipeline creation finish.
4. Select **Main Mesh** in that section to return to the existing mesh renderer. This
   releases Sparse Brick/NanoVDB GPU allocations and restores camera-driven LOD and
   terrain editing once any in-flight converter process has finished.

The renderer backend selector is available only in the Settings window; F5/F6/F7 are not used for benchmark switching.

Keep the camera at the same position while comparing modes. The volume renderer uses a 1 m field, the same bounds and camera parameters. Main's mesh LOD remains the control case.

## Diagnostics

The UI shows source revision, selected page count, CPU snapshot bytes, GPU buffer bytes,
FP64 availability and NanoVDB converter/upload status.

The run logs are written under `RimClone.Engine/logs/<run-id>/`. The `events.log`
contains a dedicated `[BENCH]` stream for each stand lifecycle. It records:

- backend selections, pending requests and automatic switches;
- page selection, source snapshot capture, SDF construction and serialization timings;
- exact SSBO sizes, device storage-buffer limit and each staging/GPU upload duration;
- descriptor and graphics-pipeline creation timings, including failures;
- NanoVDB converter path, process start/exit code, duration, output size and stderr;
- per-backend `FRAME_WINDOW` CPU/frame-interval summaries and GPU
  `GPU_TIMESTAMP_WINDOW` summaries tagged with `MainMesh`, `SparseBrick` or `NanoVDB`;
- deferred snapshot preparation in Main Mesh mode, snapshot disposal on return to editing,
  and one-shot GPU resource release when leaving a volume backend.

The existing `[GPU]` events and `performance.csv` remain available for the general
engine/LOD profile. Benchmark logging is event-based and aggregates frame timings
once per second; it does not write a log line every frame.
- `GPU_DEVICE_SELECTED` (selected Vulkan device and optional shaderFloat64 support)

## Regression tests

Run the existing terrain test executable, which now also validates the volume
snapshot/page-table layout, 1/256 m signed quantization, solid/air serialization,
NanoVDB GridData header offsets, and parity of the composed Sparse Brick and
NanoVDB shader sources:

```powershell
dotnet run --project .\RimClone.Engine.Terrain.Tests
```

These tests validate CPU-side layout and shader-source composition. They do not
replace a real GLSL compiler, NanoVDB conversion, Vulkan validation layers or a
visual run on the target GPU.

## Scope and limitations

- The current Sparse Brick path is a Vulkan storage/read benchmark. It does **not**
  yet implement a GPU free-list allocator, dynamic page creation/deletion, GPU brush
  mutation, or GPU LOD generation.
- The NanoVDB grid is constructed once from the shared source snapshot by the
  standalone CPU converter. The Vulkan renderer reads it through PNanoVDB. This
  does **not** benchmark NanoVDB CUDA topology mutation; those upstream kernels use
  CUDA/CUB and are not executed by this AMD/Vulkan-compatible stand.
- Both volume backends are read-only after initialization. Main's existing brush
  editing remains available before capture; editing is paused while the captured
  snapshot is active so both backends always represent exactly the same source
  revision.
- The current stand is a renderer prototype and has not yet been performance- or
  visual-validated on the target PC. Compare FPS and GPU timestamp windows only
  after confirming both volume paths render the same terrain correctly.
