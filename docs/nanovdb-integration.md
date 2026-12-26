# NanoVDB GPU volume preview

This integration uses the official OpenVDB NanoVDB PNanoVDB.h GLSL accessors to render a Float LevelSet directly in a Vulkan fragment shader.

## Create a raw test grid

The fixture generator uses NanoVDB's header-only sphere builder. Point NANOVDB_ROOT to the openvdb/nanovdb folder from an OpenVDB checkout (the folder containing the nanovdb subfolder).

PowerShell:

```powershell
cmake -S tools/nanovdb-fixture -B out/nanovdb-fixture -DNANOVDB_ROOT="C:/src/openvdb/nanovdb"
cmake --build out/nanovdb-fixture --config Release
.\out\nanovdb-fixture\Release\nanovdb-fixture.exe "$PWD/sphere.rawgrid"
$env:RIMCLONE_NANOVDB_RAW_GRID = (Resolve-Path .\sphere.rawgrid).Path
dotnet run --project .\RimClone.Engine
```

Linux:

```bash
cmake -S tools/nanovdb-fixture -B out/nanovdb-fixture -DNANOVDB_ROOT="$HOME/src/openvdb/nanovdb"
cmake --build out/nanovdb-fixture --config Release
./out/nanovdb-fixture/nanovdb-fixture ./sphere.rawgrid
RIMCLONE_NANOVDB_RAW_GRID="$PWD/sphere.rawgrid" dotnet run --project RimClone.Engine
```

When the environment variable is absent, normal terrain rendering is unchanged. When present, the renderer uploads the raw grid once to a persistent Vulkan storage buffer and draws a full-screen triangle whose fragment shader ray-marches the NanoVDB SDF. The conventional terrain pass remains active underneath the preview; the NanoVDB image is drawn above it and below ImGui.

The NanoVDB GLSL header contains double-precision map helpers. Device selection queries shaderFloat64 and enables it when available; preview initialization reports a clear failure and leaves normal terrain rendering active when the feature is unavailable. Successful initialization logs NANOVDB_GPU_RENDER_READY. That log means upload and pipeline creation completed; visually verify the sphere in the window to confirm the shader's runtime samples.

## Scope

- One uncompressed raw grid payload, not the outer multi-grid/compressed .nvdb container.
- FloatGrid + LevelSet only.
- The preview fixture is a radius-16 sphere, centered at the camera target, with unit voxels and a 4-unit narrow band.
- Grid topology/value data is not modified by the preview path.
- This is a direct SDF volume-rendering proof, not yet the persistent edit/page-residency or material/flag system for the full terrain.

NanoVDB LevelSet values are negative inside and positive outside. RimClone's positive-solid convention must be applied at the terrain consumer boundary; the preview uses NanoVDB's native sign convention and does not mutate source bytes.
