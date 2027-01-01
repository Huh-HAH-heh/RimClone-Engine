using System.Numerics;
using Brutal.JoltApi;
using Brutal.Numerics;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.Navigation;

internal readonly record struct FootholdContact(
    Vector3 Position,
    Vector3 Normal,
    bool IsValid,
    Vector3 SupportVelocity)
{
    public static FootholdContact Invalid =>
        new(Vector3.Zero, Vector3.UnitY, false, Vector3.Zero);
}

/// <summary>
/// Finds a real walkable support using one cached Jolt sphere shape cast.
/// Terrain density is used only when the corresponding terrain collider is not resident.
/// </summary>
internal sealed class FootholdQuery : IDisposable
{
    private const float SphereRadius = 0.12f;
    private const float CastUp = 0.20f;
    private const float CastDown = 0.55f;
    private const float MinimumNormalY = 0.05f;
    private const int MaximumHits = 32;

    private readonly TerrainPhysicsWorld _physics;
    private readonly Shape _sphere;
    private readonly ShapeCastSettings _settings;
    private bool _disposed;

    public FootholdQuery(TerrainPhysicsWorld physics)
    {
        _physics = physics ?? throw new ArgumentNullException(nameof(physics));
        using SphereShapeSettings sphereSettings = SphereShapeSettings.Create(SphereRadius);
        _sphere = sphereSettings.CreateShape();
        _settings = ShapeCastSettings.Create();
        _settings.SetBackFaceMode(BackFaceMode.CollideWithBackFaces);
    }

    public bool FindBestFoothold(Vector3 desiredWorldPos, out FootholdContact contact) =>
        FindBestFoothold(desiredWorldPos, Vector3.UnitY, out contact);

    internal bool FindBestFoothold(
        Vector3 desiredWorldPos,
        Vector3 supportUp,
        out FootholdContact contact)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        contact = FootholdContact.Invalid;
        if (!IsFinite(desiredWorldPos))
            return false;

        float upLengthSquared = supportUp.LengthSquared();
        supportUp = float.IsFinite(upLengthSquared) && upLengthSquared > 1e-8f
            ? Vector3.Normalize(supportUp)
            : Vector3.UnitY;

        Vector3 startPosition = desiredWorldPos + supportUp * CastUp;
        Vector3 endPosition = desiredWorldPos - supportUp * CastDown;
        float3 start = new(startPosition.X, startPosition.Y, startPosition.Z);
        float3 end = new(endPosition.X, endPosition.Y, endPosition.Z);
        float3 direction = new(
            -supportUp.X * (CastUp + CastDown),
            -supportUp.Y * (CastUp + CastDown),
            -supportUp.Z * (CastUp + CastDown));

        AABox bounds = AABox.Create(start, SphereRadius);
        AABox endBounds = AABox.Create(end, SphereRadius);
        bounds.Encapsulate(in endBounds);

        RShapeCast cast = new()
        {
            Shape = _sphere,
            Scale = new float3(1f, 1f, 1f),
            CenterOfMassStart = float4x4.CreateTranslation(start),
            Direction = direction,
            ShapeWorldBounds = bounds
        };

        Span<ShapeCastResult> hits = stackalloc ShapeCastResult[MaximumHits];
        uint written = _physics.GetFootholdNarrowPhaseQuery().CastShape(
            in cast,
            _settings,
            default,
            hits,
            out _);

        bool found = false;
        float bestFraction = float.PositiveInfinity;
        for (int i = 0; i < (int)written; i++)
        {
            ShapeCastResult hit = hits[i];
            if (hit.BodyID2 == uint.MaxValue ||
                !_physics.IsFootholdSupportBody(hit.BodyID2) ||
                !float.IsFinite(hit.Fraction) ||
                hit.Fraction < 0f ||
                hit.Fraction > 1f ||
                hit.Fraction >= bestFraction)
                continue;

            // Jolt's penetration axis points from the cast sphere to the hit shape.
            Vector3 normal = new(
                -hit.PenetrationAxis.X,
                -hit.PenetrationAxis.Y,
                -hit.PenetrationAxis.Z);
            float normalLengthSquared = normal.LengthSquared();
            if (!float.IsFinite(normalLengthSquared) || normalLengthSquared < 1e-8f)
                continue;
            normal /= MathF.Sqrt(normalLengthSquared);

            float supportDot = supportUp == Vector3.UnitY
                ? normal.Y
                : Vector3.Dot(normal, supportUp);
            if (!float.IsFinite(supportDot) || supportDot < MinimumNormalY)
                continue;

            Vector3 position = new(
                hit.ContactPointOn2.X,
                hit.ContactPointOn2.Y,
                hit.ContactPointOn2.Z);
            if (!IsFinite(position))
                continue;

            contact = new FootholdContact(
                position,
                normal,
                true,
                _physics.GetFootholdSupportVelocity(hit.BodyID2));
            bestFraction = hit.Fraction;
            found = true;
        }

        if (found)
            return true;

        // Sparse/unloaded terrain still has a deterministic, versioned density source.
        // This fallback is intentionally limited to world-up walking, never CubeGrid.
        if (Vector3.Dot(supportUp, Vector3.UnitY) >= 0.985f &&
            _physics.TryFindTerrainDensityFoothold(
                desiredWorldPos,
                CastUp,
                CastDown,
                out Vector3 sourcePosition,
                out Vector3 sourceNormal) &&
            Vector3.Dot(sourceNormal, supportUp) >= MinimumNormalY)
        {
            contact = new FootholdContact(
                sourcePosition, sourceNormal, true, Vector3.Zero);
            return true;
        }

        return false;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _settings.Dispose();
        _sphere.Dispose();
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) &&
        float.IsFinite(value.Y) &&
        float.IsFinite(value.Z);
}
