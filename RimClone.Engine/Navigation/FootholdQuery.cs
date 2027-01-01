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
/// Living units use the continuous SparseBrick SDF for terrain support.
/// Jolt shape casts are reserved for CubeGrid and other physical bodies.
/// </summary>
internal sealed class FootholdQuery : IDisposable
{
    private const float SphereRadius = 0.12f;
    private const float CastUp = 0.20f;
    private const float CastDown = 0.55f;
    private const float MinimumNormalY = 0.05f;
    private const int MaximumHits = 32;
    private const float TerrainSearchMargin = 0.25f;

    private readonly TerrainPhysicsWorld _physics;
    private readonly Shape _sphere;
    private readonly Shape _movementSphere;
    private readonly ShapeCastSettings _settings;
    private TerrainDensitySnapshot? _source;
    private uint[]? _pageTable;
    private bool _disposed;

    public FootholdQuery(TerrainPhysicsWorld physics)
    {
        _physics = physics ?? throw new ArgumentNullException(nameof(physics));
        using SphereShapeSettings sphereSettings = SphereShapeSettings.Create(SphereRadius);
        _sphere = sphereSettings.CreateShape();
        using SphereShapeSettings movementSphereSettings = SphereShapeSettings.Create(0.20f);
        _movementSphere = movementSphereSettings.CreateShape();
        _settings = ShapeCastSettings.Create();
        _settings.SetBackFaceMode(BackFaceMode.CollideWithBackFaces);
    }

    public void BeginFrame()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _source = _physics.CaptureHumanoidTerrainSnapshot(out _pageTable);
    }

    public bool FindBestFoothold(Vector3 desiredWorldPos, out FootholdContact contact) =>
        FindBestFoothold(desiredWorldPos, Vector3.UnitY, out contact);

    internal bool TrySampleRenderedSdf(
        Vector3 worldPosition,
        out float signedDistance)
    {
        signedDistance = float.PositiveInfinity;
        if (_disposed || !IsFinite(worldPosition))
            return false;

        EnsureSnapshot();
        TerrainDensitySnapshot? source = _source;
        if (source is null)
            return false;

        signedDistance = _pageTable is not null
            ? TerrainSparseBrickMesher.SampleSparseDistance(
                source, _pageTable,
                worldPosition.X, worldPosition.Y, worldPosition.Z)
            : SampleSourceDistance(source, worldPosition);

        return float.IsFinite(signedDistance);
    }

    internal Vector3 SampleRenderedSdfNormal(Vector3 worldPosition)
    {
        if (_disposed || !IsFinite(worldPosition))
            return Vector3.UnitY;

        EnsureSnapshot();
        TerrainDensitySnapshot? source = _source;
        if (source is null)
            return Vector3.UnitY;

        if (_pageTable is not null)
            return TerrainSparseBrickMesher.SampleSparseNormal(
                source, _pageTable, worldPosition);

        const float gradientRadius =
            TerrainVolumeBenchSnapshot.VoxelSizeMeters * 0.75f;
        Vector3 dx = new(gradientRadius, 0f, 0f);
        Vector3 dy = new(0f, gradientRadius, 0f);
        Vector3 dz = new(0f, 0f, gradientRadius);
        Vector3 gradient = new(
            SampleSourceDistance(source, worldPosition + dx) -
            SampleSourceDistance(source, worldPosition - dx),
            SampleSourceDistance(source, worldPosition + dy) -
            SampleSourceDistance(source, worldPosition - dy),
            SampleSourceDistance(source, worldPosition + dz) -
            SampleSourceDistance(source, worldPosition - dz));
        float lengthSquared = gradient.LengthSquared();
        return float.IsFinite(lengthSquared) && lengthSquared > 1e-10f
            ? gradient / MathF.Sqrt(lengthSquared)
            : Vector3.UnitY;
    }

    private static float SampleSourceDistance(
        TerrainDensitySnapshot source,
        Vector3 worldPosition)
    {
        Vector3 grid = (worldPosition - source.OriginMeters) /
                       TerrainGrid.SampleSpacingMeters;
        int x0 = (int)MathF.Floor(grid.X);
        int y0 = (int)MathF.Floor(grid.Y);
        int z0 = (int)MathF.Floor(grid.Z);
        float tx = grid.X - x0;
        float ty = grid.Y - y0;
        float tz = grid.Z - z0;

        float d000 = Encode(x0, y0, z0);
        float d100 = Encode(x0 + 1, y0, z0);
        float d010 = Encode(x0, y0 + 1, z0);
        float d110 = Encode(x0 + 1, y0 + 1, z0);
        float d001 = Encode(x0, y0, z0 + 1);
        float d101 = Encode(x0 + 1, y0, z0 + 1);
        float d011 = Encode(x0, y0 + 1, z0 + 1);
        float d111 = Encode(x0 + 1, y0 + 1, z0 + 1);
        float z0Value = Lerp(Lerp(d000, d100, tx), Lerp(d010, d110, tx), ty);
        float z1Value = Lerp(Lerp(d001, d101, tx), Lerp(d011, d111, tx), ty);
        return Lerp(z0Value, z1Value, tz);

        float Encode(int x, int y, int z)
        {
            if ((uint)x >= (uint)source.WidthSamples ||
                (uint)z >= (uint)source.DepthSamples ||
                y >= source.HeightSamples)
                return TerrainVolumeBenchSnapshot.DistanceBandMeters;
            if (y < 0)
                return -TerrainVolumeBenchSnapshot.DistanceBandMeters;

            return TerrainVolumeBenchSnapshot.DecodeSignedDistance(
                TerrainVolumeBenchSnapshot.EncodeSignedDistanceFromMainDensity(
                    source.GetDensity(x, y, z)));
        }
    }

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
            ? supportUp / MathF.Sqrt(upLengthSquared)
            : Vector3.UnitY;

        bool terrainFound = false;
        FootholdContact terrainContact = FootholdContact.Invalid;
        if (Vector3.Dot(supportUp, Vector3.UnitY) >= 0.985f)
        {
            EnsureSnapshot();
            terrainFound = _physics.TryFindTerrainDensityFoothold(
                _source!,
                _pageTable,
                desiredWorldPos,
                CastUp,
                CastDown + TerrainSearchMargin,
                out Vector3 terrainPosition,
                out Vector3 terrainNormal);
            if (terrainFound && Vector3.Dot(terrainNormal, supportUp) >= MinimumNormalY)
                terrainContact = new FootholdContact(
                    terrainPosition, terrainNormal, true, Vector3.Zero);
            else
                terrainFound = false;
        }

        // The filter excludes terrain MeshShapes before narrow phase. A deck,
        // CubeGrid, or dynamic item can still override the underlying SDF floor.
        if (_physics.HasHumanoidPhysicsSupportBodies &&
            TryFindPhysicsSupport(desiredWorldPos, supportUp, out FootholdContact physicsContact))
        {
            contact = physicsContact;
            return true;
        }

        if (terrainFound)
        {
            contact = terrainContact;
            return true;
        }

        return false;
    }

    internal Vector3 ClipMovement(
        Vector3 capsuleCenter,
        Vector3 displacement,
        float capsuleHeight,
        Vector3 capsuleUp)
    {
        float lengthSquared = displacement.LengthSquared();
        if (!float.IsFinite(lengthSquared) || lengthSquared < 1e-8f ||
            !IsFinite(capsuleCenter) || !float.IsFinite(capsuleHeight) || capsuleHeight <= 0f ||
            !_physics.HasHumanoidPhysicsSupportBodies)
            return displacement;

        float upLengthSquared = capsuleUp.LengthSquared();
        capsuleUp = float.IsFinite(upLengthSquared) && upLengthSquared > 1e-8f
            ? capsuleUp / MathF.Sqrt(upLengthSquared)
            : Vector3.UnitY;

        const float radius = 0.20f;
        float segmentHalfHeight = MathF.Max(0f, capsuleHeight * 0.5f - radius);
        float nearestFraction = 1f;
        float length = MathF.Sqrt(lengthSquared);
        NarrowPhaseQuery query = _physics.GetFootholdNarrowPhaseQuery();
        Span<ShapeCastResult> hits = stackalloc ShapeCastResult[MaximumHits];

        // Three spheres sweep the capsule axis. The persistent body filter
        // excludes terrain MeshShapes and leaves CubeGrid/dynamic blockers.
        for (int level = -1; level <= 1; level++)
        {
            Vector3 startPosition = capsuleCenter + capsuleUp * (segmentHalfHeight * level);
            Vector3 endPosition = startPosition + displacement;
            float3 start = new(startPosition.X, startPosition.Y, startPosition.Z);
            AABox bounds = AABox.Create(start, radius);
            AABox endBounds = AABox.Create(
                new float3(endPosition.X, endPosition.Y, endPosition.Z), radius);
            bounds.Encapsulate(in endBounds);
            RShapeCast cast = new()
            {
                Shape = _movementSphere,
                Scale = new float3(1f, 1f, 1f),
                CenterOfMassStart = float4x4.CreateTranslation(start),
                Direction = new float3(displacement.X, displacement.Y, displacement.Z),
                ShapeWorldBounds = bounds
            };

            uint written = query.CastShape(
                in cast, _settings, default, hits, out _,
                bodyFilter: _physics.HumanoidCollisionBodyFilter);
            for (int i = 0; i < (int)written; i++)
            {
                ShapeCastResult hit = hits[i];
                if (hit.BodyID2 == uint.MaxValue ||
                    !float.IsFinite(hit.Fraction) ||
                    hit.Fraction < 0f || hit.Fraction > 1f ||
                    hit.Fraction >= nearestFraction ||
                    !_physics.IsHumanoidPhysicsSupportBody(hit.BodyID2))
                    continue;
                nearestFraction = hit.Fraction;
            }
        }

        if (nearestFraction >= 1f)
            return displacement;
        float allowedFraction = Math.Clamp(
            nearestFraction - 0.025f / MathF.Max(length, 0.025f), 0f, 1f);
        return displacement * allowedFraction;
    }

    private bool TryFindPhysicsSupport(
        Vector3 desiredWorldPos,
        Vector3 supportUp,
        out FootholdContact contact)
    {
        contact = FootholdContact.Invalid;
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
            out _,
            bodyFilter: _physics.HumanoidCollisionBodyFilter);

        float bestFraction = float.PositiveInfinity;
        for (int i = 0; i < (int)written; i++)
        {
            ShapeCastResult hit = hits[i];
            if (hit.BodyID2 == uint.MaxValue ||
                !float.IsFinite(hit.Fraction) ||
                hit.Fraction < 0f ||
                hit.Fraction > 1f ||
                hit.Fraction >= bestFraction)
                continue;

            Vector3 normal = new(
                -hit.PenetrationAxis.X,
                -hit.PenetrationAxis.Y,
                -hit.PenetrationAxis.Z);
            float normalLengthSquared = normal.LengthSquared();
            if (!float.IsFinite(normalLengthSquared) || normalLengthSquared < 1e-8f)
                continue;
            normal /= MathF.Sqrt(normalLengthSquared);

            float supportDot = Vector3.Dot(normal, supportUp);
            if (!float.IsFinite(supportDot) || supportDot < MinimumNormalY)
                continue;

            Vector3 position = new(
                hit.ContactPointOn2.X,
                hit.ContactPointOn2.Y,
                hit.ContactPointOn2.Z);
            if (!IsFinite(position) ||
                !_physics.IsHumanoidPhysicsSupportBody(hit.BodyID2))
                continue;

            contact = new FootholdContact(
                position,
                normal,
                true,
                _physics.GetFootholdSupportVelocity(hit.BodyID2));
            bestFraction = hit.Fraction;
        }

        return contact.IsValid;
    }

    private void EnsureSnapshot()
    {
        if (_source is null || _source.Version != _physics.TerrainSourceVersion)
            _source = _physics.CaptureHumanoidTerrainSnapshot(out _pageTable);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _settings.Dispose();
        _movementSphere.Dispose();
        _sphere.Dispose();
        _source = null;
        _pageTable = null;
    }

    private static float Lerp(float a, float b, float amount) =>
        a + (b - a) * amount;

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) &&
        float.IsFinite(value.Y) &&
        float.IsFinite(value.Z);
}
