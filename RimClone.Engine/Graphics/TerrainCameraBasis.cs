using System.Numerics;
using RimClone.Camera.Core;

namespace RimClone.Engine.Graphics;

/// <summary>
/// Camera basis and perspective transform shared by terrain ray tests, markers
/// and entity rendering. Vulkan uses a positive-height viewport.
/// </summary>
internal readonly struct TerrainCameraBasis
{
    public readonly Vector3 Position;
    public readonly Vector3 Forward;
    public readonly Vector3 Right;
    public readonly Vector3 Up;
    public readonly float FocalLength;
    public readonly float Aspect;
    public readonly float Width;
    public readonly float Height;

    private TerrainCameraBasis(Vector3 position, Vector3 forward, Vector3 right,
        Vector3 up, float focalLength, float aspect, float width, float height)
    {
        Position = position;
        Forward = forward;
        Right = right;
        Up = up;
        FocalLength = focalLength;
        Aspect = aspect;
        Width = width;
        Height = height;
    }

    public static TerrainCameraBasis Create(in CameraState camera, float fovDegrees,
        float width, float height) =>
        Create(camera.Yaw, camera.Pitch, camera.Distance, camera.Target,
            fovDegrees, width, height);

    public static TerrainCameraBasis Create(float yaw, float pitch, float distance,
        Vector3 target, float fovDegrees, float width, float height)
    {
        width = Math.Max(1f, width);
        height = Math.Max(1f, height);
        float sinPitch = MathF.Sin(pitch);
        float cosPitch = MathF.Cos(pitch);
        float sinYaw = MathF.Sin(yaw);
        float cosYaw = MathF.Cos(yaw);
        Vector3 offset = new(
            -distance * cosPitch * sinYaw,
            distance * sinPitch,
            distance * cosPitch * cosYaw);
        Vector3 position = target + offset;
        Vector3 forward = Vector3.Normalize(target - position);
        Vector3 rightCandidate = Vector3.Cross(forward, Vector3.UnitY);
        Vector3 right = rightCandidate.LengthSquared() > 1e-8f
            ? Vector3.Normalize(rightCandidate)
            : Vector3.UnitX;
        Vector3 up = Vector3.Normalize(Vector3.Cross(right, forward));
        float halfFov = Math.Clamp(fovDegrees, 25f, 110f) * (MathF.PI / 360f);
        return new TerrainCameraBasis(position, forward, right, up,
            1f / MathF.Tan(halfFov), width / height, width, height);
    }

    public bool TryCreateRay(Vector2 pixel, out Vector3 origin, out Vector3 direction)
    {
        origin = Position;
        direction = default;
        if (!float.IsFinite(pixel.X) || !float.IsFinite(pixel.Y) ||
            pixel.X < 0f || pixel.Y < 0f || pixel.X >= Width || pixel.Y >= Height)
            return false;
        float ndcX = pixel.X * (2f / Width) - 1f;
        float cameraUpNdc = 1f - pixel.Y * (2f / Height);
        Vector3 ray = Forward +
            Right * (ndcX * Aspect / FocalLength) +
            Up * (cameraUpNdc / FocalLength);
        float lengthSquared = ray.LengthSquared();
        if (!float.IsFinite(lengthSquared) || lengthSquared < 1e-12f)
            return false;
        direction = ray / MathF.Sqrt(lengthSquared);
        return true;
    }

    public bool TryProjectWorldToPixel(Vector3 worldPosition, out Vector2 pixel,
        out float viewDepth)
    {
        Vector3 relative = worldPosition - Position;
        viewDepth = Vector3.Dot(relative, Forward);
        pixel = default;
        if (!float.IsFinite(viewDepth) || viewDepth <= 0.1f)
            return false;
        float ndcX = Vector3.Dot(relative, Right) * FocalLength /
                     (viewDepth * Aspect);
        float ndcY = -Vector3.Dot(relative, Up) * FocalLength / viewDepth;
        pixel = new Vector2(
            (ndcX + 1f) * 0.5f * Width,
            (ndcY + 1f) * 0.5f * Height);
        return float.IsFinite(pixel.X) && float.IsFinite(pixel.Y);
    }
}
