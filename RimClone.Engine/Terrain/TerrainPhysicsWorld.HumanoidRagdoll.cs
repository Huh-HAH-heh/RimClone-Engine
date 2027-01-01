using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using Brutal.JoltApi;
using Brutal.Numerics;
using Brutal.Strings;
using RimClone.Engine.Characters;
using RimClone.Engine.Diagnostics;

namespace RimClone.Engine.Terrain;

internal sealed partial class TerrainPhysicsWorld
{
    private Skeleton _humanoidRagdollSkeleton;
    private RagdollSettings _humanoidRagdollSettings;
    private bool _humanoidRagdollReady;
    private readonly List<uint> _humanoidFragmentBodies = new(16);
    private TwoBodyConstraint _humanoidGrabConstraint;
    private uint _humanoidGrabAnchorBody;
    private uint _humanoidGrabTargetBody;
    private bool _hasHumanoidGrab;

    internal SkeletonPose CreateHumanoidSkeletonPose(HumanoidRigAsset rig, float modelScale)
    {
        EnsureHumanoidRagdollSettings(rig, modelScale);
        SkeletonPose pose = SkeletonPose.Create();
        if (pose.IsNull())
            throw new InvalidOperationException("Jolt failed to create a humanoid SkeletonPose.");
        pose.SetSkeleton(_humanoidRagdollSkeleton);
        return pose;
    }

    internal Ragdoll CreateHumanoidRagdoll(
        SkeletonPose pose,
        uint collisionGroup,
        ulong userData)
    {
        if (!_humanoidRagdollReady)
            throw new InvalidOperationException("Humanoid ragdoll settings are not initialized.");

        Span<float4x4> jointMatrices = pose.GetJointMatrices();
        if (jointMatrices.Length != HumanoidRagdollDefinition.Bones.Length)
            throw new InvalidOperationException(
                $"Ragdoll pose has {jointMatrices.Length} joint matrices; " +
                $"expected {HumanoidRagdollDefinition.Bones.Length}.");

        // This creates/assigns a GroupFilterTable and disables collisions
        // for parent/child and currently overlapping capsule pairs.
        _humanoidRagdollSettings.DisableParentChildCollisions(
            jointMatrices, minSeparationDistance: 0.025f);
        if (!_humanoidRagdollSettings.Stabilize())
            throw new InvalidOperationException("Jolt could not stabilize humanoid ragdoll constraints.");

        Ragdoll ragdoll = _humanoidRagdollSettings.CreateRagdoll(
            collisionGroup, userData, _physicsSystem);
        if (ragdoll.IsNull())
            throw new InvalidOperationException("Jolt failed to create a humanoid Ragdoll.");

        try
        {
            ragdoll.SetPose(pose);
            ragdoll.GetRootTransform(out float3 rawRootPosition, out _);
            if (!PinHumanoidRagdollTerrain(
                    ragdoll,
                    new Vector3(rawRootPosition.X, rawRootPosition.Y, rawRootPosition.Z),
                    radiusMeters: 4f))
                throw new InvalidOperationException(
                    "Could not synchronously pin terrain colliders around the humanoid ragdoll.");
            int projectedCapsules = ProjectHumanoidRagdollCapsules(
                ragdoll, Activation.DontActivate, clearanceMeters: 0.06f);
            SetHumanoidRagdollMotors(ragdoll, enabled: false);
            ragdoll.ResetWarmStart();
            ragdoll.AddToPhysicsSystem(Activation.Activate);
            TerrainDiagnostics.Engine(
                $"HUMANOID_RAGDOLL_SDF_PROJECTED bodies={ragdoll.GetBodyCount()} capsules={projectedCapsules} clearance=0.06m terrainPins=local");
            return ragdoll;
        }
        catch
        {
            ReadOnlySpan<uint> bodyIds = ragdoll.GetBodyIDs();
            if (!bodyIds.IsEmpty)
                _ragdollTerrainPins.Remove(bodyIds[0]);
            ragdoll.Dispose();
            throw;
        }
    }

    internal void SetHumanoidRagdollMotors(Ragdoll ragdoll, bool enabled)
    {
        if (ragdoll.IsNull())
            return;

        MotorState state = enabled ? MotorState.Position : MotorState.Off;
        float swingTorqueLimit = enabled ? 70f : 0f;
        float twistTorqueLimit = enabled ? 55f : 0f;
        float hingeTorqueLimit = enabled ? 55f : 0f;
        int constraintCount = (int)ragdoll.GetConstraintCount();

        for (int i = 0; i < constraintCount; i++)
        {
            using TwoBodyConstraint baseConstraint = ragdoll.GetConstraint(i);
            ConstraintSubType subtype = baseConstraint.GetSubType();

            if (subtype == ConstraintSubType.SwingTwist)
            {
                SwingTwistConstraint constraint =
                    Unsafe.BitCast<TwoBodyConstraint, SwingTwistConstraint>(baseConstraint);
                MotorSettings swingMotor = constraint.GetSwingMotorSettings();
                MotorSettings twistMotor = constraint.GetTwistMotorSettings();

                swingMotor.SetMaxTorqueLimit(swingTorqueLimit);
                twistMotor.SetMaxTorqueLimit(twistTorqueLimit);
                constraint.SetSwingMotorState(state);
                constraint.SetTwistMotorState(state);
                constraint.ResetWarmStart();
            }
            else if (subtype == ConstraintSubType.Hinge)
            {
                HingeConstraint constraint =
                    Unsafe.BitCast<TwoBodyConstraint, HingeConstraint>(baseConstraint);
                MotorSettings motor = constraint.GetMotorSettings();
                motor.SetMaxTorqueLimit(hingeTorqueLimit);
                constraint.SetMotorState(state);
                constraint.ResetWarmStart();
            }
        }
    }

    internal void RemoveHumanoidRagdoll(Ragdoll ragdoll)
    {
        if (ragdoll.IsNull())
            return;
        ReadOnlySpan<uint> bodyIds = ragdoll.GetBodyIDs();
        if (!bodyIds.IsEmpty)
            _ragdollTerrainPins.Remove(bodyIds[0]);
        ragdoll.RemoveFromPhysicsSystem();
        ragdoll.Dispose();
    }

    internal void SetHumanoidRagdollGravity(Ragdoll ragdoll, bool zeroGravity)
    {
        if (ragdoll.IsNull())
            return;
        ReadOnlySpan<uint> bodyIds = ragdoll.GetBodyIDs();
        float gravityFactor = zeroGravity ? 0f : 1f;
        for (int i = 0; i < bodyIds.Length; i++)
            _bodyInterface.SetGravityFactor(bodyIds[i], gravityFactor);
    }

    internal int RecoverHumanoidRagdollPenetrations(Ragdoll ragdoll)
    {
        if (ragdoll.IsNull())
            return 0;
        return ProjectHumanoidRagdollCapsules(
            ragdoll, Activation.Activate, clearanceMeters: 0.06f);
    }

    private bool PinHumanoidRagdollTerrain(
        Ragdoll ragdoll,
        Vector3 focus,
        float radiusMeters)
    {
        ReadOnlySpan<uint> bodyIds = ragdoll.GetBodyIDs();
        if (bodyIds.IsEmpty || !IsFinite(focus) ||
            !float.IsFinite(radiusMeters) || radiusMeters < 0f)
            return false;

        var pins = new HashSet<TerrainPhysicsChunkCoord>(16);
        _ragdollTerrainPins[bodyIds[0]] = pins;
        TerrainDensitySnapshot source = _world.CaptureDensitySnapshot();
        int requiredChunks = 0;
        int failedChunks = 0;
        SparseBrickPhysicsState? sparseState = Volatile.Read(ref _sparseBrickState);
        Vector3 origin = _world.OriginMeters;
        int maxX = (_world.WidthSamples - 2) / ChunkSizeMeters;
        int maxZ = (_world.DepthSamples - 2) / ChunkSizeMeters;
        float radiusSquared = radiusMeters * radiusMeters;
        int minX = Math.Clamp(
            (int)MathF.Floor((focus.X - radiusMeters - origin.X) / ChunkSizeMeters), 0, maxX);
        int endX = Math.Clamp(
            (int)MathF.Floor((focus.X + radiusMeters - origin.X) / ChunkSizeMeters), 0, maxX);
        int minZ = Math.Clamp(
            (int)MathF.Floor((focus.Z - radiusMeters - origin.Z) / ChunkSizeMeters), 0, maxZ);
        int endZ = Math.Clamp(
            (int)MathF.Floor((focus.Z + radiusMeters - origin.Z) / ChunkSizeMeters), 0, maxZ);

        for (int z = minZ; z <= endZ; z++)
        for (int x = minX; x <= endX; x++)
        {
            float chunkMinX = origin.X + x * ChunkSizeMeters;
            float chunkMinZ = origin.Z + z * ChunkSizeMeters;
            float probeX = Math.Clamp(focus.X, chunkMinX, chunkMinX + ChunkSizeMeters);
            float probeZ = Math.Clamp(focus.Z, chunkMinZ, chunkMinZ + ChunkSizeMeters);
            float dx = probeX - focus.X;
            float dz = probeZ - focus.Z;
            if (dx * dx + dz * dz > radiusSquared)
                continue;

            float surfaceY = FindCollisionSurfaceHeight(
                source, sparseState, probeX, probeZ,
                focus.Y, TerrainWorldData.WorldHeightMeters);
            int surfaceChunkY = WorldToChunkY(surfaceY, origin);
            int maxY = (_world.HeightSamples - 2) / ChunkSizeMeters;
            for (int y = Math.Max(0, surfaceChunkY - 1);
                 y <= Math.Min(maxY, surfaceChunkY + 1);
                 y++)
            {
                var chunk = new TerrainPhysicsChunkCoord(x, y, z);
                _desiredChunks.Add(chunk);
                pins.Add(chunk);
                requiredChunks++;
                if (!TryEnsureTerrainChunkResident(chunk, source))
                {
                    failedChunks++;
                    QueueBuild(chunk);
                }
            }
        }

        TerrainDiagnostics.Engine(
            $"PHYSICS_RAGDOLL_TERRAIN_PINNED rootBody={bodyIds[0]} chunks={requiredChunks} failed={failedChunks} radius={radiusMeters:0.##}m");
        return failedChunks == 0;
    }

    private int ProjectHumanoidRagdollCapsules(
        Ragdoll ragdoll,
        Activation activation,
        float clearanceMeters)
    {
        ReadOnlySpan<uint> bodyIds = ragdoll.GetBodyIDs();
        int count = Math.Min(bodyIds.Length, HumanoidRagdollDefinition.Bones.Length);
        if (count == 0)
            return 0;

        TerrainDensitySnapshot source = _world.CaptureDensitySnapshot();
        SparseBrickPhysicsState? sparseState = Volatile.Read(ref _sparseBrickState);
        uint[]? pageTable = sparseState is not null && sparseState.SourceVersion == source.Version
            ? sparseState.PageTable
            : null;
        int projected = 0;

        // Five centerline samples cover each of the 11 capsules' cylindrical axis.
        // The largest penetration is projected outward, then checked again.
        for (int i = 0; i < count; i++)
        {
            uint bodyId = bodyIds[i];
            if (bodyId == uint.MaxValue)
                continue;

            _bodyInterface.GetPositionAndRotation(
                bodyId, out float3 rawPosition, out floatQuat rawRotation);
            Vector3 center = new(rawPosition.X, rawPosition.Y, rawPosition.Z);
            if (!IsFinite(center))
                continue;

            Quaternion rotation = Quaternion.Normalize(new Quaternion(
                rawRotation.X, rawRotation.Y, rawRotation.Z, rawRotation.W));
            Vector3 axis = Vector3.Transform(Vector3.UnitY, rotation);
            float radius = HumanoidRagdollDefinition.CapsuleRadii[i] *
                           HumanoidRagdollDefinition.CapsuleRadiusScale;
            float halfHeight = HumanoidRagdollDefinition.CapsuleHalfHeights[i];
            bool moved = false;

            for (int pass = 0; pass < 3; pass++)
            {
                float worstPenetration = 0f;
                Vector3 correctionNormal = Vector3.UnitY;
                for (int sampleIndex = 0; sampleIndex < 5; sampleIndex++)
                {
                    float axialOffset = halfHeight * (sampleIndex * 0.5f - 1f);
                    Vector3 samplePosition = center + axis * axialOffset;
                    float sdf = pageTable is not null
                        ? TerrainSparseBrickMesher.SampleSparseDistance(
                            source, pageTable,
                            samplePosition.X, samplePosition.Y, samplePosition.Z)
                        : -SampleDensity(source, samplePosition);
                    float penetration = radius + clearanceMeters - sdf;
                    if (!float.IsFinite(penetration) || penetration <= worstPenetration)
                        continue;

                    Vector3 normal = pageTable is not null
                        ? TerrainSparseBrickMesher.SampleSparseNormal(
                            source, pageTable, samplePosition)
                        : SampleTerrainDensityNormal(source, samplePosition);
                    float normalLengthSquared = normal.LengthSquared();
                    if (!float.IsFinite(normalLengthSquared) || normalLengthSquared < 1e-8f)
                        continue;

                    worstPenetration = penetration;
                    correctionNormal = normal / MathF.Sqrt(normalLengthSquared);
                }

                if (worstPenetration <= 0.005f)
                    break;

                center += correctionNormal * (worstPenetration + 0.01f);
                moved = true;
            }

            bool remainsPenetrating = false;
            for (int sampleIndex = 0; sampleIndex < 5; sampleIndex++)
            {
                float axialOffset = halfHeight * (sampleIndex * 0.5f - 1f);
                Vector3 samplePosition = center + axis * axialOffset;
                float sdf = pageTable is not null
                    ? TerrainSparseBrickMesher.SampleSparseDistance(
                        source, pageTable,
                        samplePosition.X, samplePosition.Y, samplePosition.Z)
                    : -SampleDensity(source, samplePosition);
                if (float.IsFinite(sdf) &&
                    sdf < radius + clearanceMeters - 0.01f)
                {
                    remainsPenetrating = true;
                    break;
                }
            }

            if (remainsPenetrating)
            {
                if (activation == Activation.DontActivate)
                    throw new InvalidOperationException(
                        $"Ragdoll capsule {i} remains inside terrain after SDF projection.");
                continue;
            }

            if (!moved)
                continue;

            _bodyInterface.SetPositionAndRotation(
                bodyId,
                new float3(center.X, center.Y, center.Z),
                rawRotation,
                activation);

            if (activation == Activation.Activate)
            {
                float3 velocity = _bodyInterface.GetLinearVelocity(bodyId);
                Vector3 normalAtCenter = pageTable is not null
                    ? TerrainSparseBrickMesher.SampleSparseNormal(source, pageTable, center)
                    : SampleTerrainDensityNormal(source, center);
                float inwardVelocity =
                    velocity.X * normalAtCenter.X +
                    velocity.Y * normalAtCenter.Y +
                    velocity.Z * normalAtCenter.Z;
                if (inwardVelocity < 0f)
                {
                    velocity.X -= normalAtCenter.X * inwardVelocity;
                    velocity.Y -= normalAtCenter.Y * inwardVelocity;
                    velocity.Z -= normalAtCenter.Z * inwardVelocity;
                    _bodyInterface.SetLinearVelocity(bodyId, velocity);
                }
            }
            projected++;
        }

        return projected;
    }

    private static Vector3 SampleTerrainDensityNormal(
        TerrainDensitySnapshot source,
        Vector3 position)
    {
        const float step = 0.5f;
        Vector3 dx = new(step, 0f, 0f);
        Vector3 dy = new(0f, step, 0f);
        Vector3 dz = new(0f, 0f, step);
        Vector3 gradient = new(
            SampleDensity(source, position + dx) - SampleDensity(source, position - dx),
            SampleDensity(source, position + dy) - SampleDensity(source, position - dy),
            SampleDensity(source, position + dz) - SampleDensity(source, position - dz));
        float lengthSquared = gradient.LengthSquared();
        return float.IsFinite(lengthSquared) && lengthSquared > 1e-10f
            ? -gradient / MathF.Sqrt(lengthSquared)
            : Vector3.UnitY;
    }

    internal bool SeverHumanoidRagdollPart(Ragdoll ragdoll, HumanoidBodyPart part)
    {
        if (ragdoll.IsNull() || !_humanoidRagdollReady)
            return false;

        int bodyIndex = HumanoidRagdollDefinition.GetJointForPart(part);
        if (bodyIndex < 0)
            return false;

        int constraintIndex =
            _humanoidRagdollSettings.GetConstraintIndexForBodyIndex(bodyIndex);
        if (constraintIndex < 0 || constraintIndex >= (int)ragdoll.GetConstraintCount())
            return false;

        TwoBodyConstraint constraint = ragdoll.GetConstraint(constraintIndex);
        try
        {
            constraint.SetEnabled(false);
            constraint.ResetWarmStart();
        }
        finally
        {
            constraint.Dispose();
        }
        return true;
    }

    private void EnsureHumanoidRagdollSettings(HumanoidRigAsset rig, float modelScale)
    {
        if (_humanoidRagdollReady)
            return;

        Skeleton skeleton = Skeleton.Create();
        RagdollSettings settings = RagdollSettings.Create();
        bool committed = false;
        try
        {
            ReadOnlySpan<HumanoidBone> bones = HumanoidRagdollDefinition.Bones;
            ReadOnlySpan<int> parents = HumanoidRagdollDefinition.ParentIndices;
            for (int i = 0; i < bones.Length; i++)
            {
                string name = bones[i].ToString();
                var name8 = new String8(Encoding.UTF8.GetBytes(name));
                skeleton.AddJoint(name8, parents[i]);
            }

            skeleton.CalculateParentJointIndices();
            if (!skeleton.AreJointsCorrectlyOrdered())
                throw new InvalidOperationException("Humanoid ragdoll skeleton joints are not parent-first.");

            settings.SetSkeleton(skeleton);
            settings.SetPartCount(bones.Length);
            NativeHandleSpan<BodyCreationSettings> parts = settings.GetParts();

            for (int i = 0; i < bones.Length; i++)
            {
                using var shapeSettings = CapsuleShapeSettings.Create(
                    HumanoidRagdollDefinition.CapsuleHalfHeights[i],
                    HumanoidRagdollDefinition.CapsuleRadii[i] *
                    HumanoidRagdollDefinition.CapsuleRadiusScale);
                using Shape shape = shapeSettings.CreateShape();
                if (shape.IsNull())
                    throw new InvalidOperationException($"Failed to create ragdoll capsule for {bones[i]}.");

                // GetParts() returns borrowed views into RagdollSettings storage.
                // Never Dispose these handles: they are owned by the native vector.
                BodyCreationSettings body = parts[i];
                body.SetShape(shape);
                body.SetMotionType(MotionType.Dynamic);
                body.SetObjectLayer(DynamicObjectLayer);
                body.SetMotionQuality(MotionQuality.LinearCast);
                body.SetFriction(0.90f);
                body.SetRestitution(0.05f);
                body.SetLinearDamping(0.45f);
                body.SetAngularDamping(0.75f);

                int parentIndex = parents[i];
                if (parentIndex < 0)
                    continue;

                if (!rig.TryGetBoneNodeIndex(bones[i], out int childNode) ||
                    !rig.TryGetBoneNodeIndex(bones[parentIndex], out int parentNode))
                    throw new InvalidDataException(
                        $"Rig is missing {bones[i]} or its ragdoll parent {bones[parentIndex]}.");

                Matrix4x4 childWorld = rig.GetBindPoseNodeWorldMatrix(childNode);
                Matrix4x4 parentWorld = rig.GetBindPoseNodeWorldMatrix(parentNode);
                if (!Matrix4x4.Invert(parentWorld, out Matrix4x4 inverseParent) ||
                    !Matrix4x4.Decompose(parentWorld, out _, out Quaternion parentRotation, out Vector3 parentPosition) ||
                    !Matrix4x4.Decompose(childWorld, out _, out Quaternion childRotation, out Vector3 childPosition) ||
                    !Matrix4x4.Decompose(
                        childWorld * inverseParent,
                        out _, out _, out Vector3 childOffset))
                    throw new InvalidDataException($"Invalid bind-pose constraint frame for {bones[i]}.");

                HumanoidJointProfile profile = HumanoidRagdollDefinition.GetProfile(bones[i]);
                if (profile.Kind == HumanoidJointConstraintKind.None)
                    throw new InvalidDataException($"Missing ragdoll joint profile for {bones[i]}.");

                Vector3 boneAxisModel = childPosition - parentPosition;
                float boneLengthSquared = boneAxisModel.LengthSquared();
                if (!float.IsFinite(boneLengthSquared) || boneLengthSquared < 1e-8f)
                    throw new InvalidDataException($"Invalid bind-pose bone direction for {bones[i]}.");
                boneAxisModel /= MathF.Sqrt(boneLengthSquared);

                Vector3 bendDirectionModel = profile.BendDirection -
                    boneAxisModel * Vector3.Dot(profile.BendDirection, boneAxisModel);
                float bendLengthSquared = bendDirectionModel.LengthSquared();
                if (!float.IsFinite(bendLengthSquared) || bendLengthSquared < 1e-8f)
                    throw new InvalidDataException($"Invalid anatomical bend plane for {bones[i]}.");
                bendDirectionModel /= MathF.Sqrt(bendLengthSquared);

                // Constraint vectors are specified in each body's local COM frame.
                // Transforming the same BindPose directions into both body frames
                // keeps the two reference frames aligned at the physical rest pose.
                Vector3 twistAxis1 = ToLocalDirection(boneAxisModel, parentRotation);
                Vector3 twistAxis2 = ToLocalDirection(boneAxisModel, childRotation);
                Vector3 planeAxis1 = ToLocalDirection(bendDirectionModel, parentRotation);
                Vector3 planeAxis2 = ToLocalDirection(bendDirectionModel, childRotation);
                Vector3 hingeAxisModel = Vector3.Normalize(
                    Vector3.Cross(boneAxisModel, bendDirectionModel));

                if (profile.Kind == HumanoidJointConstraintKind.Hinge)
                {
                    // Knees and elbows are true one-way hinges. Jolt's SwingTwist
                    // cone exposes symmetric half angles only; a hinge gives the
                    // exact [0, max] flexion range and locks reverse bending/twist.
                    using var constraint = HingeConstraintSettings.Create();
                    constraint.SetSpace(ConstraintSpace.LocalToBodyCOM);
                    constraint.SetPoint1(ToFloat3(childOffset * modelScale));
                    constraint.SetPoint2(default);
                    constraint.SetHingeAxis1(ToFloat3(
                        ToLocalDirection(hingeAxisModel, parentRotation)));
                    constraint.SetHingeAxis2(ToFloat3(
                        ToLocalDirection(hingeAxisModel, childRotation)));
                    constraint.SetNormalAxis1(ToFloat3(twistAxis1));
                    constraint.SetNormalAxis2(ToFloat3(twistAxis2));
                    constraint.SetLimitsMin(0f);
                    constraint.SetLimitsMax(profile.HingeMaxAngleRadians);
                    constraint.SetMaxFrictionTorque(1.2f);

                    using var hingeMotor = MotorSettings.Create(
                        frequency: 2.6f,
                        damping: 0.95f,
                        forceLimit: 55f,
                        torqueLimit: 55f);
                    constraint.SetMotorSettings(hingeMotor);
                    settings.SetPartToParent(i, constraint);
                }
                else
                {
                    using var constraint = SwingTwistConstraintSettings.Create();
                    constraint.SetSpace(ConstraintSpace.LocalToBodyCOM);
                    constraint.SetPosition1(ToFloat3(childOffset * modelScale));
                    constraint.SetPosition2(default);
                    constraint.SetTwistAxis1(ToFloat3(twistAxis1));
                    constraint.SetTwistAxis2(ToFloat3(twistAxis2));
                    constraint.SetPlaneAxis1(ToFloat3(planeAxis1));
                    constraint.SetPlaneAxis2(ToFloat3(planeAxis2));
                    constraint.SetSwingType(SwingType.Pyramid);
                    constraint.SetNormalHalfConeAngle(profile.NormalHalfConeRadians);
                    constraint.SetPlaneHalfConeAngle(profile.PlaneHalfConeRadians);
                    constraint.SetTwistMinAngle(-profile.TwistLimitRadians);
                    constraint.SetTwistMaxAngle(profile.TwistLimitRadians);
                    constraint.SetMaxFrictionTorque(1.2f);

                    using var swingMotor = MotorSettings.Create(
                        frequency: 3.0f,
                        damping: 0.92f,
                        forceLimit: 70f,
                        torqueLimit: 70f);
                    using var twistMotor = MotorSettings.Create(
                        frequency: 2.6f,
                        damping: 0.95f,
                        forceLimit: 55f,
                        torqueLimit: 55f);
                    constraint.SetSwingMotorSettings(swingMotor);
                    constraint.SetTwistMotorSettings(twistMotor);
                    settings.SetPartToParent(i, constraint);
                }
            }

            settings.CalculateBodyIndexToConstraintIndex();
            settings.CalculateConstraintPriorities();

            _humanoidRagdollSkeleton = skeleton;
            _humanoidRagdollSettings = settings;
            _humanoidRagdollReady = true;
            committed = true;
        }
        finally
        {
            if (!committed)
            {
                settings.Dispose();
                skeleton.Dispose();
            }
        }
    }

    private static Vector3 ToLocalDirection(Vector3 modelDirection, Quaternion bindWorldRotation)
    {
        Vector3 local = Vector3.Transform(
            modelDirection, Quaternion.Inverse(Quaternion.Normalize(bindWorldRotation)));
        float lengthSquared = local.LengthSquared();
        if (!float.IsFinite(lengthSquared) || lengthSquared < 1e-8f)
            throw new InvalidDataException("Invalid local humanoid ragdoll constraint axis.");
        return local / MathF.Sqrt(lengthSquared);
    }

    internal void SpawnHumanoidLimbFragment(
        Vector3 position,
        Vector3 impulse,
        float radius,
        float halfHeight)
    {
        if (!IsFinite(position) || !_physicsSystemCreated || _disposed)
            return;

        using var shapeSettings = CapsuleShapeSettings.Create(
            MathF.Max(0.025f, halfHeight),
            Math.Clamp(radius, 0.035f, 0.18f));
        using Shape shape = shapeSettings.CreateShape();
        if (shape.IsNull())
            return;

        using var bodySettings = BodyCreationSettings.Create(
            shape,
            new float3(position.X, position.Y, position.Z),
            floatQuat.Identity,
            MotionType.Dynamic,
            DynamicObjectLayer);
        bodySettings.SetFriction(0.72f);
        bodySettings.SetLinearDamping(0.06f);
        bodySettings.SetAngularDamping(0.14f);

        uint bodyId = _bodyInterface.CreateAndAddBody(bodySettings, Activation.Activate);
        if (bodyId == uint.MaxValue)
            return;

        _humanoidFragmentBodies.Add(bodyId);
        _bodyInterface.AddImpulse(bodyId, ToFloat3(impulse));
    }

    internal bool TryFindHumanoidGridSupport(Vector3 position, out Vector3 up)
    {
        up = Vector3.UnitY;
        if (!IsFinite(position))
            return false;

        ReadOnlySpan<Vector3> directions = GridSupportDirections;
        float nearest = float.PositiveInfinity;
        bool found = false;
        for (int i = 0; i < directions.Length; i++)
        {
            Vector3 direction = directions[i];
            RRayCast ray = new()
            {
                Origin = ToFloat3(position),
                Direction = ToFloat3(direction * 1.35f)
            };
            RayCastResult hit = default;
            if (!_physicsSystem.GetNarrowPhaseQuery().CastRay(
                    in ray, ref hit, bodyFilter: HumanoidCollisionBodyFilter))
                continue;
            if (!_gridBodies.Contains(hit.BodyID) && !_staticGridBodies.Contains(hit.BodyID))
                continue;

            float distance = hit.Fraction * 1.35f;
            if (distance >= nearest)
                continue;

            _bodyInterface.GetPositionAndRotation(
                hit.BodyID, out _, out floatQuat rawRotation);
            Quaternion bodyRotation = Quaternion.Normalize(new Quaternion(
                rawRotation.X, rawRotation.Y, rawRotation.Z, rawRotation.W));
            Span<Vector3> faceAxes = stackalloc Vector3[6]
            {
                Vector3.Transform(Vector3.UnitX, bodyRotation),
                -Vector3.Transform(Vector3.UnitX, bodyRotation),
                Vector3.Transform(Vector3.UnitY, bodyRotation),
                -Vector3.Transform(Vector3.UnitY, bodyRotation),
                Vector3.Transform(Vector3.UnitZ, bodyRotation),
                -Vector3.Transform(Vector3.UnitZ, bodyRotation)
            };
            Vector3 facing = -direction;
            float bestAlignment = float.NegativeInfinity;
            Vector3 faceNormal = Vector3.UnitY;
            for (int axis = 0; axis < faceAxes.Length; axis++)
            {
                float alignment = Vector3.Dot(faceAxes[axis], facing);
                if (alignment <= bestAlignment)
                    continue;
                bestAlignment = alignment;
                faceNormal = faceAxes[axis];
            }

            nearest = distance;
            up = faceNormal;
            found = true;
        }

        return found;
    }

    internal bool TryGrabHumanoidNearest(
        Vector3 handPosition,
        Vector3 targetPosition,
        float reach,
        out uint grabbedBody)
    {
        grabbedBody = uint.MaxValue;
        ReleaseHumanoidGrab();
        if (!IsFinite(handPosition) || !IsFinite(targetPosition))
            return false;

        Vector3 direction = targetPosition - handPosition;
        float distance = direction.Length();
        if (distance < 0.05f)
            return false;
        direction /= distance;
        distance = MathF.Min(distance, Math.Max(0.1f, reach));

        RRayCast ray = new()
        {
            Origin = ToFloat3(handPosition),
            Direction = ToFloat3(direction * distance)
        };
        RayCastResult hit = default;
        if (!_physicsSystem.GetNarrowPhaseQuery().CastRay(in ray, ref hit))
            return false;

        uint targetId = hit.BodyID;
        if (targetId == uint.MaxValue ||
            _bodyInterface.GetMotionType(targetId) != MotionType.Dynamic)
            return false;

        using var anchorShapeSettings = SphereShapeSettings.Create(0.055f);
        using Shape anchorShape = anchorShapeSettings.CreateShape();
        if (anchorShape.IsNull())
            return false;

        using var anchorSettings = BodyCreationSettings.Create(
            anchorShape,
            ToFloat3(handPosition),
            floatQuat.Identity,
            MotionType.Kinematic,
            DynamicObjectLayer);
        uint anchorId = _bodyInterface.CreateAndAddBody(anchorSettings, Activation.Activate);
        if (anchorId == uint.MaxValue)
            return false;

        TwoBodyConstraint constraint = default;
        bool added = false;
        try
        {
            BodyLockInterface lockInterface = _physicsSystem.GetBodyLockInterface();
            BodyLockWrite anchorLock;
            BodyLockWrite targetLock;
            if (anchorId < targetId)
            {
                anchorLock = BodyLockWrite.Create(lockInterface, anchorId);
                targetLock = BodyLockWrite.Create(lockInterface, targetId);
            }
            else
            {
                targetLock = BodyLockWrite.Create(lockInterface, targetId);
                anchorLock = BodyLockWrite.Create(lockInterface, anchorId);
            }

            using (anchorLock)
            using (targetLock)
            {
                if (!anchorLock.Succeeded() || !targetLock.Succeeded())
                    return false;

                Body anchorBody = anchorLock.GetBody();
                Body targetBody = targetLock.GetBody();
                using var settings = DistanceConstraintSettings.Create();
                settings.SetSpace(ConstraintSpace.WorldSpace);
                Vector3 hitPoint = handPosition + direction * (distance * hit.Fraction);
                settings.SetPoint1(ToFloat3(handPosition));
                settings.SetPoint2(ToFloat3(hitPoint));
                settings.SetMinDistance(-1f);
                settings.SetMaxDistance(-1f);
                constraint = settings.Create(anchorBody, targetBody);
                if (constraint.IsNull())
                    return false;
                _physicsSystem.AddConstraint(constraint);
                added = true;
            }

            _humanoidGrabConstraint = constraint;
            _humanoidGrabAnchorBody = anchorId;
            _humanoidGrabTargetBody = targetId;
            _hasHumanoidGrab = true;
            grabbedBody = targetId;
            return true;
        }
        finally
        {
            if (!_hasHumanoidGrab)
            {
                if (!constraint.IsNull())
                {
                    if (added)
                        _physicsSystem.RemoveConstraint(constraint);
                    constraint.Dispose();
                }
                if (_bodyInterface.IsAdded(anchorId))
                    _bodyInterface.RemoveBody(anchorId);
                _bodyInterface.DestroyBody(anchorId);
            }
        }
    }

    internal void UpdateHumanoidGrab(Vector3 handPosition, float deltaTime)
    {
        if (!_hasHumanoidGrab)
            return;
        if (!_bodyInterface.IsAdded(_humanoidGrabAnchorBody) ||
            !_bodyInterface.IsAdded(_humanoidGrabTargetBody))
        {
            ReleaseHumanoidGrab();
            return;
        }

        _bodyInterface.MoveKinematic(
            _humanoidGrabAnchorBody,
            ToFloat3(handPosition),
            floatQuat.Identity,
            Math.Clamp(deltaTime, 1f / 240f, 1f / 20f));
    }

    internal void ReleaseHumanoidGrab()
    {
        if (!_hasHumanoidGrab)
            return;

        _physicsSystem.RemoveConstraint(_humanoidGrabConstraint);
        _humanoidGrabConstraint.Dispose();
        if (_bodyInterface.IsAdded(_humanoidGrabAnchorBody))
            _bodyInterface.RemoveBody(_humanoidGrabAnchorBody);
        _bodyInterface.DestroyBody(_humanoidGrabAnchorBody);
        _hasHumanoidGrab = false;
        _humanoidGrabAnchorBody = 0;
        _humanoidGrabTargetBody = 0;
        _humanoidGrabConstraint = default;
    }

    internal bool HasHumanoidGrab => _hasHumanoidGrab;

    private static readonly Vector3[] GridSupportDirections =
    [
        Vector3.UnitY, -Vector3.UnitY,
        Vector3.UnitX, -Vector3.UnitX,
        Vector3.UnitZ, -Vector3.UnitZ
    ];

    private static float3 ToFloat3(Vector3 value) => new(value.X, value.Y, value.Z);

    internal bool IsHumanoidRagdollAtRest(
        Ragdoll ragdoll,
        float maximumLinearSpeed,
        float maximumAngularSpeed)
    {
        if (ragdoll.IsNull())
            return false;

        ReadOnlySpan<uint> bodyIds = ragdoll.GetBodyIDs();
        if (bodyIds.IsEmpty)
            return false;

        float linearLimitSquared = maximumLinearSpeed * maximumLinearSpeed;
        float angularLimitSquared = maximumAngularSpeed * maximumAngularSpeed;
        for (int i = 0; i < bodyIds.Length; i++)
        {
            uint bodyId = bodyIds[i];
            if (!_bodyInterface.IsAdded(bodyId))
                return false;

            float3 linear = _bodyInterface.GetLinearVelocity(bodyId);
            float3 angular = _bodyInterface.GetAngularVelocity(bodyId);
            float linearSquared =
                linear.X * linear.X + linear.Y * linear.Y + linear.Z * linear.Z;
            float angularSquared =
                angular.X * angular.X + angular.Y * angular.Y + angular.Z * angular.Z;
            if (linearSquared > linearLimitSquared ||
                angularSquared > angularLimitSquared)
                return false;
        }

        return true;
    }

    internal void DisposeHumanoidRagdollResources()
    {
        ReleaseHumanoidGrab();

        for (int i = _humanoidFragmentBodies.Count - 1; i >= 0; i--)
        {
            uint bodyId = _humanoidFragmentBodies[i];
            if (_bodyInterface.IsAdded(bodyId))
                _bodyInterface.RemoveBody(bodyId);
            _bodyInterface.DestroyBody(bodyId);
        }
        _humanoidFragmentBodies.Clear();

        if (_humanoidRagdollReady)
        {
            _humanoidRagdollSettings.Dispose();
            _humanoidRagdollSkeleton.Dispose();
            _humanoidRagdollSettings = default;
            _humanoidRagdollSkeleton = default;
            _humanoidRagdollReady = false;
        }
    }
}
