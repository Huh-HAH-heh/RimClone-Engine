using System.Numerics;

namespace RimClone.Engine.Terrain;

/// <summary>
/// Conservative camera frustum matching the terrain vertex shader projection.
/// All six planes are precomputed once per frame and reused for every tile.
/// </summary>
internal readonly struct TerrainCameraFrustum
{
    private const float FocalLength = 2.25f;
    private const float NearPlane = 0.1f;
    private const float FarPlane = 12_000f;
    private const float FrustumPadding = 0.06f;

    private readonly Vector3 _cameraTarget;
    private readonly Vector4 _near;
    private readonly Vector4 _far;
    private readonly Vector4 _left;
    private readonly Vector4 _right;
    private readonly Vector4 _bottom;
    private readonly Vector4 _top;

    public bool IsValid { get; }
    public Vector3 CameraTarget => _cameraTarget;

    public void CopyPlanesTo(Span<Vector4> destination)
    {
        if (destination.Length < 6)
            throw new ArgumentException("A frustum requires six output planes.", nameof(destination));

        if (!IsValid)
        {
            destination[..6].Clear();
            return;
        }

        destination[0] = _near;
        destination[1] = _far;
        destination[2] = _left;
        destination[3] = _right;
        destination[4] = _bottom;
        destination[5] = _top;
    }

    private TerrainCameraFrustum(
        Vector3 cameraTarget,
        Vector4 near,
        Vector4 far,
        Vector4 left,
        Vector4 right,
        Vector4 bottom,
        Vector4 top)
    {
        _cameraTarget = cameraTarget;
        _near = near;
        _far = far;
        _left = left;
        _right = right;
        _bottom = bottom;
        _top = top;
        IsValid = true;
    }

    public static TerrainCameraFrustum Create(
        Vector3 cameraTarget,
        float yaw,
        float pitch,
        float cameraDistance,
        float aspectRatio)
    {
        if (!float.IsFinite(cameraTarget.X) ||
            !float.IsFinite(cameraTarget.Y) ||
            !float.IsFinite(cameraTarget.Z) ||
            !float.IsFinite(yaw) ||
            !float.IsFinite(pitch) ||
            !float.IsFinite(cameraDistance) ||
            cameraDistance <= 0f ||
            !float.IsFinite(aspectRatio) ||
            aspectRatio <= 0f)
            return default;

        float sinYaw = MathF.Sin(yaw);
        float cosYaw = MathF.Cos(yaw);
        float sinPitch = MathF.Sin(pitch);
        float cosPitch = MathF.Cos(pitch);

        // These basis vectors match the view-space transform in the vertex shader.
        Vector3 forward = new(
            sinYaw * cosPitch,
            -sinPitch,
            -cosYaw * cosPitch);
        Vector3 right = new(cosYaw, 0f, sinYaw);
        Vector3 up = new(
            sinYaw * sinPitch,
            cosPitch,
            -cosYaw * sinPitch);

        float horizontalSlope = aspectRatio / FocalLength + FrustumPadding;
        float verticalSlope = 1f / FocalLength + FrustumPadding;
        float farDistance = FarPlane - cameraDistance;

        return new TerrainCameraFrustum(
            cameraTarget,
            new Vector4(forward, cameraDistance - NearPlane),
            new Vector4(-forward, farDistance),
            new Vector4(right + forward * horizontalSlope, horizontalSlope * cameraDistance),
            new Vector4(-right + forward * horizontalSlope, horizontalSlope * cameraDistance),
            new Vector4(up + forward * verticalSlope, verticalSlope * cameraDistance),
            new Vector4(-up + forward * verticalSlope, verticalSlope * cameraDistance));
    }

    /// <summary>
    /// Returns false only when the entire AABB is outside at least one frustum
    /// plane. Invalid camera or bounds data deliberately disables culling.
    /// </summary>
    public bool Intersects(
        Vector3 boundsMin,
        Vector3 boundsMax,
        float expansionMeters = 0f)
    {
        if (!IsValid ||
            !float.IsFinite(boundsMin.X) ||
            !float.IsFinite(boundsMin.Y) ||
            !float.IsFinite(boundsMin.Z) ||
            !float.IsFinite(boundsMax.X) ||
            !float.IsFinite(boundsMax.Y) ||
            !float.IsFinite(boundsMax.Z) ||
            boundsMin.X > boundsMax.X ||
            boundsMin.Y > boundsMax.Y ||
            boundsMin.Z > boundsMax.Z)
            return true;

        Vector3 center = (boundsMin + boundsMax) * 0.5f - _cameraTarget;
        float expansion = float.IsFinite(expansionMeters)
            ? MathF.Max(0f, expansionMeters)
            : float.PositiveInfinity;
        if (!float.IsFinite(expansion))
            return true;

        Vector3 extent = (boundsMax - boundsMin) * 0.5f + new Vector3(expansion);

        return !Outside(_near, center, extent) &&
               !Outside(_far, center, extent) &&
               !Outside(_left, center, extent) &&
               !Outside(_right, center, extent) &&
               !Outside(_bottom, center, extent) &&
               !Outside(_top, center, extent);
    }

    private static bool Outside(Vector4 plane, Vector3 center, Vector3 extent)
    {
        float maximum =
            plane.X * center.X +
            plane.Y * center.Y +
            plane.Z * center.Z +
            plane.W +
            MathF.Abs(plane.X) * extent.X +
            MathF.Abs(plane.Y) * extent.Y +
            MathF.Abs(plane.Z) * extent.Z;

        return maximum < 0f;
    }
}
