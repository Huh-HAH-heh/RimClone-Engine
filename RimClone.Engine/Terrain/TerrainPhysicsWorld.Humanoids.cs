using System.Numerics;
using System.Threading;
using Brutal.JoltApi;
using Brutal.Numerics;

namespace RimClone.Engine.Terrain;

internal sealed partial class TerrainPhysicsWorld
{
    private const int HumanoidCapsuleLevels = 64;
    private const float HumanoidCapsuleRadius = 0.20f;
    private const float HumanoidCapsuleMinHeight = 0.55f;
    private const float HumanoidCapsuleMaxHeight = 1.80f;

    private Shape[] _humanoidCapsuleShapes = [];
    private float[] _humanoidCapsuleHeights = [];

    internal NarrowPhaseQuery GetFootholdNarrowPhaseQuery() =>
        _physicsSystem.GetNarrowPhaseQuery();

    internal bool TryFindSupportSurface(
        Vector3 referencePosition,
        Vector3 supportUp,
        out Vector3 surfacePosition,
        out Vector3 surfaceNormal)
    {
        surfacePosition = default;
        surfaceNormal = Vector3.UnitY;
        if (!IsFinite(referencePosition))
            return false;

        float upLengthSquared = supportUp.LengthSquared();
        supportUp = float.IsFinite(upLengthSquared) && upLengthSquared > 1e-8f
            ? supportUp / MathF.Sqrt(upLengthSquared)
            : Vector3.UnitY;

        const float castLift = 32f;
        const float castDistance = 64f;
        Vector3 rayOrigin = referencePosition + supportUp * castLift;
        Vector3 rayDirection = -supportUp * castDistance;
        RRayCast ray = new()
        {
            Origin = new float3(rayOrigin.X, rayOrigin.Y, rayOrigin.Z),
            Direction = new float3(rayDirection.X, rayDirection.Y, rayDirection.Z)
        };

        Span<RayCastResult> hits = stackalloc RayCastResult[64];
        uint written = _physicsSystem.GetNarrowPhaseQuery().CastRay(
            in ray,
            _supportRaySettings,
            hits,
            out _,
            bodyFilter: HumanoidCollisionBodyFilter);

        float bestFraction = float.PositiveInfinity;
        bool found = false;
        for (int i = 0; i < (int)written; i++)
        {
            RayCastResult hit = hits[i];
            if (hit.BodyID == uint.MaxValue ||
                !float.IsFinite(hit.Fraction) ||
                hit.Fraction < 0f ||
                hit.Fraction > 1f ||
                hit.Fraction >= bestFraction ||
                !IsFootholdSupportBody(hit.BodyID))
                continue;

            Vector3 point = rayOrigin + rayDirection * hit.Fraction;
            using BodyLockRead bodyLock = BodyLockRead.Create(
                _physicsSystem.GetBodyLockInterface(), hit.BodyID);
            if (!bodyLock.Succeeded())
                continue;

            Body body = bodyLock.GetBody();
            float3 rawNormal = body.GetWorldSpaceSurfaceNormal(
                hit.SubShapeID2,
                new float3(point.X, point.Y, point.Z));
            Vector3 normal = new(rawNormal.X, rawNormal.Y, rawNormal.Z);
            float normalLengthSquared = normal.LengthSquared();
            if (!float.IsFinite(normalLengthSquared) || normalLengthSquared < 1e-8f)
                continue;
            normal /= MathF.Sqrt(normalLengthSquared);

            // Ignore back-facing floors/ceilings. For magnetic boots the ray
            // direction is the active support-up vector, not world +Y.
            if (Vector3.Dot(normal, supportUp) < 0.05f)
                continue;

            bestFraction = hit.Fraction;
            surfacePosition = point;
            surfaceNormal = normal;
            found = true;
        }

        if (found)
            return true;

        // An unresident terrain chunk still has an authoritative versioned SDF.
        // This fallback is terrain-only; it never invents CubeGrid contacts.
        if (Vector3.Dot(supportUp, Vector3.UnitY) > 0.985f)
        {
            TerrainDensitySnapshot source = _world.CaptureDensitySnapshot();
            SparseBrickPhysicsState? sparseState = Volatile.Read(ref _sparseBrickState);
            uint[]? pageTable = sparseState is not null &&
                               sparseState.SourceVersion == source.Version
                ? sparseState.PageTable
                : null;
            if (TryFindTerrainDensityFoothold(
                    source,
                    pageTable,
                    referencePosition,
                    castLift,
                    castDistance - castLift,
                    out surfacePosition,
                    out surfaceNormal))
                return true;
        }

        return false;
    }

    internal bool TryConsumeTerrainEditNear(
        Vector3 position,
        ref long lastSourceVersion,
        float radiusMeters)
    {
        long latestVersion = Interlocked.Read(ref _latestGeometryEditVersion);
        if (latestVersion <= lastSourceVersion)
            return false;

        lastSourceVersion = latestVersion;
        if (!IsFinite(position) || !IsFinite(_latestGeometryEditMin) ||
            !IsFinite(_latestGeometryEditMax) ||
            _latestGeometryEditMin.X > _latestGeometryEditMax.X ||
            _latestGeometryEditMin.Y > _latestGeometryEditMax.Y ||
            _latestGeometryEditMin.Z > _latestGeometryEditMax.Z ||
            !float.IsFinite(radiusMeters) || radiusMeters < 0f)
            return false;

        Vector3 nearest = Vector3.Clamp(
            position, _latestGeometryEditMin, _latestGeometryEditMax);
        return Vector3.DistanceSquared(position, nearest) <= radiusMeters * radiusMeters;
    }

    internal bool ReconcileHumanoidCharacterToTerrain(
        ref CharacterVirtual character,
        float capsuleHeight,
        Vector3 capsuleUp,
        out float previousFootGap,
        out Vector3 correctedCenter,
        out bool terrainCollapse)
    {
        previousFootGap = 0f;
        correctedCenter = default;
        terrainCollapse = false;
        if (character.IsNull() || !float.IsFinite(capsuleHeight) || capsuleHeight <= 0f)
            return false;

        // A CubeGrid/dynamic support is still resolved by Jolt.
        if (character.IsSupported())
            return false;

        float3 rawCenter = character.GetPosition();
        Vector3 center = new(rawCenter.X, rawCenter.Y, rawCenter.Z);
        if (!IsFinite(center))
            return false;

        float upLengthSquared = capsuleUp.LengthSquared();
        capsuleUp = float.IsFinite(upLengthSquared) && upLengthSquared > 1e-8f
            ? capsuleUp / MathF.Sqrt(upLengthSquared)
            : Vector3.UnitY;

        Vector3 footProbe = center -
            capsuleUp * (capsuleHeight * 0.5f - HumanoidCapsuleRadius);
        TerrainDensitySnapshot source = _world.CaptureDensitySnapshot();
        SparseBrickPhysicsState? sparseState = Volatile.Read(ref _sparseBrickState);
        uint[]? pageTable = sparseState is not null && sparseState.SourceVersion == source.Version
            ? sparseState.PageTable
            : null;

        if (!TryFindTerrainDensityFoothold(
                source, pageTable, footProbe,
                castUp: 4f, castDown: 8f,
                out Vector3 surface, out Vector3 normal))
            return false;

        float cylinderHalfHeight = Math.Max(
            0.001f, capsuleHeight * 0.5f - HumanoidCapsuleRadius);
        float supportExtent = HumanoidCapsuleRadius +
            cylinderHalfHeight * MathF.Abs(Vector3.Dot(capsuleUp, normal));
        previousFootGap = Vector3.Dot(center - surface, normal) - supportExtent;

        // Excavating the support under the capsule is a real fall, not a
        // downward teleport to a lower surface.
        if (previousFootGap > 0.25f)
        {
            terrainCollapse = previousFootGap >= 1.15f;
            if (!terrainCollapse)
            {
                float3 velocity = character.GetLinearVelocity();
                float normalVelocity = velocity.X * normal.X +
                                       velocity.Y * normal.Y +
                                       velocity.Z * normal.Z;
                if (normalVelocity < -1.5f)
                {
                    float correction = -1.5f - normalVelocity;
                    velocity.X += normal.X * correction;
                    velocity.Y += normal.Y * correction;
                    velocity.Z += normal.Z * correction;
                    character.SetLinearVelocity(velocity);
                }
                character.RefreshContacts(
                    default, default, HumanoidCollisionBodyFilter, default, _tempAllocator);
            }
            return false;
        }

        const float clearance = 0.04f;
        if (previousFootGap >= -0.02f)
            return false;

        correctedCenter = surface + normal * (supportExtent + clearance);
        character.SetPosition(new float3(
            correctedCenter.X, correctedCenter.Y, correctedCenter.Z));

        float3 fallingVelocity = character.GetLinearVelocity();
        float inwardVelocity = fallingVelocity.X * normal.X +
                               fallingVelocity.Y * normal.Y +
                               fallingVelocity.Z * normal.Z;
        if (inwardVelocity < 0f)
        {
            fallingVelocity.X -= normal.X * inwardVelocity;
            fallingVelocity.Y -= normal.Y * inwardVelocity;
            fallingVelocity.Z -= normal.Z * inwardVelocity;
            character.SetLinearVelocity(fallingVelocity);
        }
        character.RefreshContacts(
            default, default, HumanoidCollisionBodyFilter, default, _tempAllocator);
        return true;
    }

    internal bool TryRecoverHumanoidCharacter(
        ref CharacterVirtual character,
        float capsuleHeight,
        Vector3 capsuleUp,
        out Vector3 correctedCenter,
        out float penetration)
    {
        correctedCenter = default;
        penetration = 0f;
        if (character.IsNull() || !float.IsFinite(capsuleHeight) || capsuleHeight <= 0f)
            return false;

        // Jolt remains authoritative for CubeGrid and dynamic object contacts.
        if (character.IsSupported())
            return false;

        float3 rawPosition = character.GetPosition();
        Vector3 center = new(rawPosition.X, rawPosition.Y, rawPosition.Z);
        if (!IsFinite(center))
            return false;

        float upLengthSquared = capsuleUp.LengthSquared();
        capsuleUp = float.IsFinite(upLengthSquared) && upLengthSquared > 1e-8f
            ? capsuleUp / MathF.Sqrt(upLengthSquared)
            : Vector3.UnitY;
        Vector3 footProbe = center -
            capsuleUp * (capsuleHeight * 0.5f - HumanoidCapsuleRadius);

        TerrainDensitySnapshot source = _world.CaptureDensitySnapshot();
        SparseBrickPhysicsState? sparseState = Volatile.Read(ref _sparseBrickState);
        uint[]? pageTable = sparseState is not null && sparseState.SourceVersion == source.Version
            ? sparseState.PageTable
            : null;
        if (!TryFindTerrainDensityFoothold(
                source, pageTable, footProbe,
                castUp: 0.85f, castDown: 1.5f,
                out Vector3 surface, out Vector3 normal))
            return false;

        float cylinderHalfHeight = Math.Max(
            0.001f, capsuleHeight * 0.5f - HumanoidCapsuleRadius);
        float supportExtent = HumanoidCapsuleRadius +
            cylinderHalfHeight * MathF.Abs(Vector3.Dot(capsuleUp, normal));
        float centerDistance = Vector3.Dot(center - surface, normal);
        float footGap = centerDistance - supportExtent;
        const float clearance = 0.04f;

        if (footGap > clearance + 0.10f)
            return false;

        float3 velocity = character.GetLinearVelocity();
        float inwardVelocity = velocity.X * normal.X +
                               velocity.Y * normal.Y +
                               velocity.Z * normal.Z;
        bool changed = false;
        if (footGap < clearance)
        {
            correctedCenter = surface + normal * (supportExtent + clearance);
            character.SetPosition(new float3(
                correctedCenter.X, correctedCenter.Y, correctedCenter.Z));
            penetration = clearance - footGap;
            changed = true;
        }

        if (inwardVelocity < 0f)
        {
            velocity.X -= normal.X * inwardVelocity;
            velocity.Y -= normal.Y * inwardVelocity;
            velocity.Z -= normal.Z * inwardVelocity;
            character.SetLinearVelocity(velocity);
            changed = true;
        }

        if (changed)
            character.RefreshContacts(
                default, default, HumanoidCollisionBodyFilter, default, _tempAllocator);
        return changed;
    }

    internal bool IsTerrainColliderResidentAt(Vector3 surfacePosition)
    {
        Vector3 origin = _world.OriginMeters;
        TerrainPhysicsChunkCoord chunk = new(
            WorldToChunkX(surfacePosition.X, origin),
            WorldToChunkY(surfacePosition.Y, origin),
            WorldToChunkZ(surfacePosition.Z, origin));
        return _terrainBodies.TryGetValue(chunk, out TerrainCollider collider) &&
               collider.SourceVersion >= _world.Version;
    }

    internal bool IsFootholdSupportBody(uint bodyId)
    {
        if (_gridBodies.Contains(bodyId))
            return true;

        long currentVersion = _world.Version;
        foreach (TerrainCollider collider in _terrainBodies.Values)
            if (collider.BodyId == bodyId &&
                collider.SourceVersion >= currentVersion)
                return true;
        return false;
    }

    internal Vector3 GetFootholdSupportVelocity(uint bodyId)
    {
        if (!IsHumanoidPhysicsSupportBody(bodyId) ||
            _bodyInterface.GetMotionType(bodyId) != MotionType.Dynamic)
            return Vector3.Zero;

        float3 velocity = _bodyInterface.GetLinearVelocity(bodyId);
        return new Vector3(velocity.X, velocity.Y, velocity.Z);
    }

    internal bool TryFindTerrainDensityFoothold(
        Vector3 desiredWorldPos,
        out Vector3 position,
        out Vector3 normal) =>
        TryFindTerrainDensityFoothold(
            _world.CaptureDensitySnapshot(),
            Volatile.Read(ref _sparseBrickState) is SparseBrickPhysicsState state &&
            state.SourceVersion == _world.Version ? state.PageTable : null,
            desiredWorldPos,
            1.5f,
            3.0f,
            out position,
            out normal);

    internal bool TryFindTerrainDensityFoothold(
        TerrainDensitySnapshot source,
        uint[]? pageTable,
        Vector3 desiredWorldPos,
        float castUp,
        float castDown,
        out Vector3 position,
        out Vector3 normal)
    {
        position = default;
        normal = Vector3.UnitY;
        if (!IsFinite(desiredWorldPos))
            return false;

        float surfaceY;
        Vector3 surfaceNormal;
        if (pageTable is not null)
        {
            float searchDistance = MathF.Max(0.05f, castUp) +
                                   MathF.Max(0.05f, castDown);
            if (!TerrainSparseBrickMesher.TryFindSurfaceYNear(
                    source, pageTable,
                    desiredWorldPos.X, desiredWorldPos.Z,
                    desiredWorldPos.Y, searchDistance,
                    out surfaceY))
                return false;

            Vector3 surface = new(desiredWorldPos.X, surfaceY, desiredWorldPos.Z);
            surfaceNormal = TerrainSparseBrickMesher.SampleSparseNormal(
                source, pageTable, surface);
        }
        else
        {
            if (!TryFindTerrainDensitySurfaceY(
                    source,
                    desiredWorldPos.X,
                    desiredWorldPos.Z,
                    desiredWorldPos.Y + MathF.Max(0.05f, castUp),
                    desiredWorldPos.Y - MathF.Max(0.05f, castDown),
                    out surfaceY))
                return false;

            // The startup fallback samples the same source trilinearly at 1 m.
            const float gradientStep = 0.5f;
            Vector3 surface = new(desiredWorldPos.X, surfaceY, desiredWorldPos.Z);
            Vector3 dx = new(gradientStep, 0f, 0f);
            Vector3 dy = new(0f, gradientStep, 0f);
            Vector3 dz = new(0f, 0f, gradientStep);
            Vector3 gradient = new(
                SampleDensity(source, surface + dx) - SampleDensity(source, surface - dx),
                SampleDensity(source, surface + dy) - SampleDensity(source, surface - dy),
                SampleDensity(source, surface + dz) - SampleDensity(source, surface - dz));
            float gradientLengthSquared = gradient.LengthSquared();
            if (!float.IsFinite(gradientLengthSquared) || gradientLengthSquared < 1e-8f)
                return false;
            surfaceNormal = -gradient / MathF.Sqrt(gradientLengthSquared);
        }

        float normalLengthSquared = surfaceNormal.LengthSquared();
        if (!float.IsFinite(normalLengthSquared) || normalLengthSquared < 1e-8f)
            return false;

        position = new Vector3(desiredWorldPos.X, surfaceY, desiredWorldPos.Z);
        normal = surfaceNormal / MathF.Sqrt(normalLengthSquared);
        return true;
    }

    private static bool TryFindTerrainDensitySurfaceY(
        TerrainDensitySnapshot source,
        float worldX,
        float worldZ,
        float upperLimit,
        float lowerLimit,
        out float surfaceY)
    {
        Vector3 origin = source.OriginMeters;
        float spacing = TerrainGrid.SampleSpacingMeters;
        float sourceMaxY = origin.Y + (source.HeightSamples - 1) * spacing;
        if (lowerLimit > upperLimit || upperLimit < origin.Y || lowerLimit > sourceMaxY)
        {
            surfaceY = default;
            return false;
        }

        float scanUpperY = MathF.Min(upperLimit, sourceMaxY);
        float scanLowerY = MathF.Max(lowerLimit, origin.Y);
        float upperY = scanUpperY;
        float upperDensity = SampleDensity(source, new Vector3(worldX, upperY, worldZ));
        int y = (int)MathF.Ceiling((upperY - origin.Y) / spacing) - 1;

        for (; y >= 0 && upperY > scanLowerY; y--)
        {
            float lowerY = MathF.Max(scanLowerY, origin.Y + y * spacing);
            if (lowerY >= upperY)
                continue;

            float lowerDensity = SampleDensity(source, new Vector3(worldX, lowerY, worldZ));
            if (lowerDensity > 0f && upperDensity <= 0f)
            {
                float solidY = lowerY;
                float airY = upperY;
                for (int iteration = 0; iteration < 18; iteration++)
                {
                    float middleY = (solidY + airY) * 0.5f;
                    if (SampleDensity(source, new Vector3(worldX, middleY, worldZ)) > 0f)
                        solidY = middleY;
                    else
                        airY = middleY;
                }
                surfaceY = (solidY + airY) * 0.5f;
                return true;
            }

            upperY = lowerY;
            upperDensity = lowerDensity;
        }

        surfaceY = default;
        return false;
    }

    internal static float GetHumanoidCapsuleHeight(float stanceHeight)
    {
        float stance = Math.Clamp(float.IsFinite(stanceHeight) ? stanceHeight : 1f, 0f, 1f);
        if (stance <= 0.35f)
        {
            float t = stance / 0.35f;
            t = t * t * (3f - 2f * t);
            return HumanoidCapsuleMinHeight + (1.05f - HumanoidCapsuleMinHeight) * t;
        }

        float standing = (stance - 0.35f) / 0.65f;
        standing = standing * standing * (3f - 2f * standing);
        return 1.05f + (HumanoidCapsuleMaxHeight - 1.05f) * standing;
    }

    internal bool TryProjectHumanoidFoot(
        Vector3 candidate,
        out Vector3 hitPosition,
        out Vector3 hitNormal)
    {
        hitPosition = candidate;
        hitNormal = Vector3.UnitY;
        if (!float.IsFinite(candidate.X) ||
            !float.IsFinite(candidate.Y) ||
            !float.IsFinite(candidate.Z))
            return false;

        TerrainDensitySnapshot source = _world.CaptureDensitySnapshot();
        float sdfY = FindSurfaceHeight(source, candidate.X, candidate.Z);
        if (!float.IsFinite(sdfY))
            return false;

        const float rayDistance = 8f;
        Vector3 rayOrigin = new(candidate.X, MathF.Max(candidate.Y + 2f, sdfY + 2f), candidate.Z);
        RRayCast ray = new()
        {
            Origin = new float3(rayOrigin.X, rayOrigin.Y, rayOrigin.Z),
            Direction = new float3(0f, -rayDistance, 0f)
        };
        RayCastResult result = default;
        float surfaceY = sdfY;
        bool rayHit = _physicsSystem.GetNarrowPhaseQuery().CastRay(
            in ray, ref result, bodyFilter: HumanoidCollisionBodyFilter);
        if (rayHit)
            surfaceY = rayOrigin.Y - rayDistance * result.Fraction;

        if (!float.IsFinite(surfaceY))
            return false;

        const float normalStep = 0.14f;
        float left = FindSurfaceHeight(source, candidate.X - normalStep, candidate.Z);
        float right = FindSurfaceHeight(source, candidate.X + normalStep, candidate.Z);
        float back = FindSurfaceHeight(source, candidate.X, candidate.Z - normalStep);
        float forward = FindSurfaceHeight(source, candidate.X, candidate.Z + normalStep);

        Vector3 normal = new(
            left - right,
            normalStep * 2f,
            back - forward);
        normal = normal.LengthSquared() > 1e-8f
            ? Vector3.Normalize(normal)
            : Vector3.UnitY;

        // A collider well above the SDF surface is a block or another physical
        // support. NarrowPhaseQuery does not return its normal in this binding,
        // so use the stable top-face fallback instead of a terrain slope.
        if (rayHit && MathF.Abs(surfaceY - sdfY) > 0.12f)
            normal = Vector3.UnitY;

        hitPosition = new Vector3(candidate.X, surfaceY, candidate.Z);
        hitNormal = normal;
        return true;
    }

    internal bool TryProjectHumanoidFoot(
        Vector3 candidate,
        Vector3 supportUp,
        out Vector3 hitPosition,
        out Vector3 hitNormal)
    {
        supportUp = supportUp.LengthSquared() > 1e-6f
            ? Vector3.Normalize(supportUp)
            : Vector3.UnitY;
        if (Vector3.Dot(supportUp, Vector3.UnitY) > 0.985f)
            return TryProjectHumanoidFoot(candidate, out hitPosition, out hitNormal);

        hitPosition = candidate;
        hitNormal = supportUp;
        if (!float.IsFinite(candidate.X) ||
            !float.IsFinite(candidate.Y) ||
            !float.IsFinite(candidate.Z))
            return false;

        const float rayDistance = 3.0f;
        Vector3 origin = candidate + supportUp * (rayDistance * 0.5f);
        RRayCast ray = new()
        {
            Origin = new float3(origin.X, origin.Y, origin.Z),
            Direction = new float3(
                -supportUp.X * rayDistance,
                -supportUp.Y * rayDistance,
                -supportUp.Z * rayDistance)
        };
        RayCastResult result = default;
        if (!_physicsSystem.GetNarrowPhaseQuery().CastRay(
                in ray, ref result, bodyFilter: HumanoidCollisionBodyFilter))
            return false;
        if (!_gridBodies.Contains(result.BodyID) &&
            !_staticGridBodies.Contains(result.BodyID))
            return false;

        hitPosition = origin - supportUp * (rayDistance * result.Fraction);
        hitNormal = supportUp;
        return true;
    }

    internal void UpdateZeroGravityCharacter(
        ref CharacterVirtual character,
        Vector3 velocity,
        Vector3 up,
        float deltaTime)
    {
        up = up.LengthSquared() > 1e-6f ? Vector3.Normalize(up) : Vector3.UnitY;
        float dt = Math.Clamp(deltaTime, 1f / 240f, 1f / 20f);
        character.SetUp(new float3(up.X, up.Y, up.Z));
        character.SetLinearVelocity(new float3(velocity.X, velocity.Y, velocity.Z));

        CharacterVirtual.ExtendedUpdateSettings settings = default;
        character.ExtendedUpdate(
            dt,
            default,
            in settings,
            default,
            default,
            HumanoidCollisionBodyFilter,
            default,
            _tempAllocator);
    }

    internal void UpdateMagBootCharacter(
        ref CharacterVirtual character,
        Vector3 tangentVelocity,
        Vector3 surfaceUp,
        float deltaTime)
    {
        surfaceUp = surfaceUp.LengthSquared() > 1e-6f
            ? Vector3.Normalize(surfaceUp)
            : Vector3.UnitY;
        float dt = Math.Clamp(deltaTime, 1f / 240f, 1f / 20f);
        character.SetUp(new float3(surfaceUp.X, surfaceUp.Y, surfaceUp.Z));

        // Remove normal drift while supported. ExtendedUpdate applies the only
        // normal acceleration, so gravity is not integrated twice.
        character.SetLinearVelocity(new float3(
            tangentVelocity.X, tangentVelocity.Y, tangentVelocity.Z));

        CharacterVirtual.ExtendedUpdateSettings settings = new()
        {
            StickToFloorStepDown = new float3(
                -surfaceUp.X * 0.5f, -surfaceUp.Y * 0.5f, -surfaceUp.Z * 0.5f),
            WalkStairsStepUp = new float3(
                surfaceUp.X * 0.6f, surfaceUp.Y * 0.6f, surfaceUp.Z * 0.6f),
            WalkStairsMinStepForward = 0.02f,
            WalkStairsStepForwardTest = 0.15f,
            WalkStairsCosAngleForwardContact = MathF.Cos(75f * MathF.PI / 180f),
            WalkStairsStepDownExtra = new float3(
                -surfaceUp.X * 0.1f, -surfaceUp.Y * 0.1f, -surfaceUp.Z * 0.1f)
        };
        Vector3 gravity = -surfaceUp * 9.81f;
        character.ExtendedUpdate(
            dt,
            new float3(gravity.X, gravity.Y, gravity.Z),
            in settings,
            default,
            default,
            HumanoidCollisionBodyFilter,
            default,
            _tempAllocator);
    }

    internal CharacterVirtual CreateHumanoidCharacter(Vector3 position)
    {
        EnsureHumanoidCapsules();

        using var settings = CharacterVirtualSettings.Create();
        settings.SetShape(_humanoidCapsuleShapes[^1]);
        settings.SetUp(new float3(0f, 1f, 0f));
        settings.SetMaxSlopeAngle(MathF.PI * 0.25f);
        settings.SetPredictiveContactDistance(0.08f);
        settings.SetCharacterPadding(0.02f);
        settings.SetPenetrationRecoverySpeed(1f);
        settings.SetMaxStrength(100f);

        CharacterVirtual character = CharacterVirtual.Create(
            settings,
            new float3(position.X, position.Y, position.Z),
            floatQuat.Identity,
            _physicsSystem);
        if (character.IsNull())
            throw new InvalidOperationException("Jolt could not create humanoid CharacterVirtual.");
        return character;
    }

    internal bool SetHumanoidCharacterHeight(
        ref CharacterVirtual character,
        float previousHeight,
        float requestedHeight,
        out float appliedHeight,
        Vector3 supportUp = default)
    {
        EnsureHumanoidCapsules();

        float height = Math.Clamp(
            requestedHeight,
            HumanoidCapsuleMinHeight,
            HumanoidCapsuleMaxHeight);
        int index = (int)MathF.Round(
            (height - HumanoidCapsuleMinHeight) /
            (HumanoidCapsuleMaxHeight - HumanoidCapsuleMinHeight) *
            (HumanoidCapsuleLevels - 1));
        index = Math.Clamp(index, 0, HumanoidCapsuleLevels - 1);
        appliedHeight = _humanoidCapsuleHeights[index];

        if (MathF.Abs(appliedHeight - previousHeight) < 1e-4f)
            return true;

        Shape shape = _humanoidCapsuleShapes[index];
        if (!character.SetShape(
                shape,
                0.12f,
                default,
                default,
                HumanoidCollisionBodyFilter,
                default,
                _tempAllocator))
        {
            appliedHeight = previousHeight;
            return false;
        }

        character.SetInnerBodyShape(shape);

        // CharacterVirtual position is the capsule center. Move it by half the
        // height delta to keep the lower cap on the same terrain contact plane.
        supportUp = supportUp.LengthSquared() > 1e-6f
            ? Vector3.Normalize(supportUp)
            : Vector3.UnitY;
        float heightDelta = (appliedHeight - previousHeight) * 0.5f;
        float3 position = character.GetPosition();
        position.X += supportUp.X * heightDelta;
        position.Y += supportUp.Y * heightDelta;
        position.Z += supportUp.Z * heightDelta;
        character.SetPosition(position);
        return true;
    }

    private void EnsureHumanoidCapsules()
    {
        if (_humanoidCapsuleShapes.Length != 0)
            return;

        var shapes = new Shape[HumanoidCapsuleLevels];
        var heights = new float[HumanoidCapsuleLevels];
        try
        {
            for (int i = 0; i < HumanoidCapsuleLevels; i++)
            {
                float height = HumanoidCapsuleMinHeight +
                    (HumanoidCapsuleMaxHeight - HumanoidCapsuleMinHeight) *
                    i / (HumanoidCapsuleLevels - 1f);
                float cylinderHalfHeight = Math.Max(
                    0.001f,
                    (height - 2f * HumanoidCapsuleRadius) * 0.5f);

                using var settings = CapsuleShapeSettings.Create(
                    cylinderHalfHeight,
                    HumanoidCapsuleRadius,
                    default);
                shapes[i] = settings.CreateShape();
                if (shapes[i].IsNull())
                    throw new InvalidOperationException(
                        $"Jolt failed to create humanoid capsule level {i}.");
                heights[i] = height;
            }
        }
        catch
        {
            for (int i = 0; i < shapes.Length; i++)
                if (!shapes[i].IsNull())
                    shapes[i].Dispose();
            throw;
        }

        _humanoidCapsuleShapes = shapes;
        _humanoidCapsuleHeights = heights;
    }

    private void DisposeHumanoidCapsules()
    {
        for (int i = _humanoidCapsuleShapes.Length - 1; i >= 0; i--)
            if (!_humanoidCapsuleShapes[i].IsNull())
                _humanoidCapsuleShapes[i].Dispose();

        _humanoidCapsuleShapes = [];
        _humanoidCapsuleHeights = [];
    }
}
