# Camera.Core

## Purpose

`Camera.Core` is the reusable, engine-independent camera subsystem shared by RimClone Engine and future .NET projects. It owns camera mathematics and motion. It must not depend on windowing, input libraries, rendering APIs, terrain data or application lifecycle.

## Dependency direction

```text
GLFW / Raylib / Stride input
          │
          ▼
    Input Adapter
          │ CameraInput
          ▼
      Camera.Core
          │ CameraState
          ▼
   Renderer Adapter
          │
          ▼
 Vulkan / Raylib / Stride
```

The adapters depend on the core contract. The core never references adapters.

## Public contracts

- `CameraInput` carries normalized movement axes, accumulated pointer deltas, wheel steps, viewport height and auto-rotation intent.
- `CameraState` carries yaw, pitch, orbit distance and target point.
- `CameraController` owns target/current state, movement speed, limits, orbit/pan/zoom math and frame-time smoothing.
- `CameraBindings` stores semantic movement keys and mouse-button chords; it contains no GLFW key codes.

## Default RimClone bindings

- Shift + RMB drag or Shift + MMB drag: orbit (two equivalent bindings).
- MMB drag without Shift: pan.
- WASD: move relative to camera yaw.
- RMB + wheel: adjust absolute movement speed.
- Mouse wheel without RMB: zoom.

The Settings → Camera and controls panel supports press-to-rebind for the four movement keys, separately configurable primary and alternate orbit chords, pan button/modifier, and the speed modifier button. Duplicate movement keys are swapped. Escape cancels capture; the engine reserves E, F1 and F2 for its own shortcuts. Values are saved as enum names in the regular engine settings JSON.

## Coordinate convention

The world uses positive Y as height (up). Positive pitch means the orbit camera is elevated above its target and looks down toward it. At yaw 0 the camera is on the +Z side and looks toward -Z. The horizontal projection of screen-up is (sin(yaw), 0, -cos(yaw)); WASD and panning use this same convention.

A renderer adapter must preserve this world-space convention when building its clip transform. Vulkan's positive-height viewport requires a clip-space Y inversion; the matching screen ray must apply the inverse sign as well. This conversion belongs in the renderer/raycaster adapter, not in terrain data.
## Reuse in another project

Reference `Camera.Core/Camera.Core.csproj`, translate platform events to `CameraInput`, call `CameraController.Update(input, deltaTime)`, then convert `CameraState` into that renderer's view/projection representation. No terrain or GPU package is required by the core.
