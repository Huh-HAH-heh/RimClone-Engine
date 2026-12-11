# Camera.Core

Reusable, engine-independent orbit camera for RimClone and other .NET projects.

## Responsibilities

- camera state and orbit math;
- keyboard movement after input has been mapped to semantic axes;
- orbit, pan and zoom targets;
- absolute movement speed;
- frame-time-based smoothing and motion limits.

The core has no GLFW, Raylib, Vulkan, ImGui, terrain or game-loop dependency. Platform input adapters translate device events into `CameraInput`; renderers consume `CameraState`.

## Minimal use

```csharp
using System.Numerics;
using RimClone.Camera.Core;

var camera = new CameraController(
    new CameraState(0.45f, 0.92f, 280f, Vector3.Zero));

CameraInput input = new(
    Movement: new Vector2(0f, 1f),
    OrbitDeltaPixels: Vector2.Zero,
    PanDeltaPixels: Vector2.Zero,
    ZoomSteps: 0f,
    SpeedSteps: 0f,
    ViewportHeight: 900f,
    AutoRotate: false);

camera.Update(input, deltaTime);
CameraState renderState = camera.State;
```
