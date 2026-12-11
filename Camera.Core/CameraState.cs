using System.Numerics;

namespace RimClone.Camera.Core;

public readonly record struct CameraState(
    float Yaw,
    float Pitch,
    float Distance,
    Vector3 Target);

public readonly record struct CameraInput(
    Vector2 Movement,
    Vector2 OrbitDeltaPixels,
    Vector2 PanDeltaPixels,
    float ZoomSteps,
    float SpeedSteps,
    float ViewportHeight,
    bool AutoRotate);
