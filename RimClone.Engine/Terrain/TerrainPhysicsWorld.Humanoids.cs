using System.Numerics;
using Brutal.JoltApi;
using Brutal.Numerics;
using Brutal.Strings;
using RimClone.Engine.Characters;

namespace RimClone.Engine.Terrain;

internal sealed partial class TerrainPhysicsWorld
{
    private const int HumanoidCapsuleLevels = 64;
    private const float HumanoidCapsuleRadius = 0.20f;
    private const float HumanoidCapsuleMinHeight = 0.55f;
    private const float HumanoidCapsuleMaxHeight = 1.80f;

    private Shape[] _humanoidCapsuleShapes = [];
    private float[] _humanoidCapsuleHeights = [];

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
        bool rayHit = _physicsSystem.GetNarrowPhaseQuery().CastRay(in ray, ref result);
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

    internal RagdollSettings CreateHumanoidRagdollSettings(
        HumanoidRigAsset rig,
        out Skeleton skeleton)
    {
        ArgumentNullException.ThrowIfNull(rig);

        skeleton = Skeleton.Create();
        RagdollSettings settings = RagdollSettings.Create();
        try
        {
            float modelScale = 1.80f / rig.SourceHeight;
            int count = SporeRagdollLayout.Bones.Length;
            Span<Vector3> jointPositions = stackalloc Vector3[count];
            Span<Vector3> bodyCenters = stackalloc Vector3[count];
            Span<Quaternion> bodyRotations = stackalloc Quaternion[count];

            for (int i = 0; i < count; i++)
            {
                HumanoidBone bone = SporeRagdollLayout.Bones[i];
                if (!rig.TryGetBoneNodeIndex(bone, out int nodeIndex))
                    throw new InvalidDataException($"Xbot rig is missing ragdoll joint {bone}.");

                Matrix4x4 bindWorld = rig.GetBindPoseNodeWorldMatrix(nodeIndex);
                jointPositions[i] = new Vector3(bindWorld.M41, bindWorld.M42, bindWorld.M43) * modelScale;

                var name = new String8(bone.ToString());
                skeleton.AddJoint(name.AsSpan(), SporeRagdollLayout.Parents[i]);
            }

            if (!skeleton.AreJointsCorrectlyOrdered())
                throw new InvalidDataException("Ragdoll skeleton joints are not parent-first.");

            settings.SetSkeleton(skeleton);
            settings.SetPartCount(count);
            NativeHandleSpan<BodyCreationSettings> parts = settings.GetParts();

            for (int i = 0; i < count; i++)
            {
                int parentIndex = SporeRagdollLayout.Parents[i];
                Vector3 start = parentIndex >= 0
                    ? jointPositions[parentIndex]
                    : jointPositions[i] - Vector3.UnitY * 0.12f;
                Vector3 end = parentIndex >= 0
                    ? jointPositions[i]
                    : jointPositions[i] + Vector3.UnitY * 0.12f;
                Vector3 segment = end - start;
                float segmentLength = segment.Length();
                Vector3 axis = segmentLength > 1e-4f
                    ? segment / segmentLength
                    : Vector3.UnitY;
                Quaternion rotation = FromTo(Vector3.UnitY, axis);
                Vector3 center = (start + end) * 0.5f;

                float radius = SporeRagdollLayout.Bones[i] switch
                {
                    HumanoidBone.Hips => 0.15f,
                    HumanoidBone.Spine2 => 0.13f,
                    HumanoidBone.Head => 0.12f,
                    HumanoidBone.LeftArm or HumanoidBone.RightArm => 0.075f,
                    HumanoidBone.LeftForeArm or HumanoidBone.RightForeArm => 0.065f,
                    HumanoidBone.LeftUpLeg or HumanoidBone.RightUpLeg => 0.105f,
                    _ => 0.09f
                };
                float halfHeight = MathF.Max(0.001f, segmentLength * 0.5f - radius);

                using var capsuleSettings = CapsuleShapeSettings.Create(halfHeight, radius, default);
                using Shape capsule = capsuleSettings.CreateShape();
                if (capsule.IsNull())
                    throw new InvalidOperationException($"Jolt failed to create ragdoll capsule {i}.");

                BodyCreationSettings part = parts[i];
                part.SetShape(capsule);
                part.SetPosition(new float3(center.X, center.Y, center.Z));
                part.SetRotation(new floatQuat(rotation.X, rotation.Y, rotation.Z, rotation.W));
                part.SetMotionType(MotionType.Dynamic);
                part.SetObjectLayer(DynamicObjectLayer);
                part.SetFriction(0.82f);
                part.SetRestitution(0.02f);
                part.SetLinearDamping(0.06f);
                part.SetAngularDamping(0.38f);
                part.SetAllowSleeping(true);

                bodyCenters[i] = center;
                bodyRotations[i] = rotation;

                if (parentIndex < 0)
                    continue;

                Vector3 pivot = jointPositions[i];
                Vector3 position1 = Vector3.Transform(
                    pivot - bodyCenters[parentIndex],
                    Quaternion.Inverse(bodyRotations[parentIndex]));
                Vector3 position2 = Vector3.Transform(
                    pivot - center,
                    Quaternion.Inverse(rotation));

                using var constraint = SwingTwistConstraintSettings.Create();
                constraint.SetSpace(ConstraintSpace.LocalToBodyCOM);
                constraint.SetPosition1(new float3(position1.X, position1.Y, position1.Z));
                constraint.SetPosition2(new float3(position2.X, position2.Y, position2.Z));
                constraint.SetTwistAxis1(new float3(0f, 1f, 0f));
                constraint.SetPlaneAxis1(new float3(1f, 0f, 0f));
                constraint.SetTwistAxis2(new float3(0f, 1f, 0f));
                constraint.SetPlaneAxis2(new float3(1f, 0f, 0f));
                constraint.SetSwingType(SwingType.Cone);
                constraint.SetNormalHalfConeAngle(0.85f);
                constraint.SetPlaneHalfConeAngle(0.85f);
                constraint.SetTwistMinAngle(-0.75f);
                constraint.SetTwistMaxAngle(0.75f);
                settings.SetPartToParent(i, constraint);
            }

            settings.CalculateConstraintPriorities();
            if (!settings.Stabilize())
                throw new InvalidOperationException("Jolt could not stabilize the humanoid ragdoll settings.");

            return settings;
        }
        catch
        {
            settings.Dispose();
            skeleton.Dispose();
            skeleton = default;
            throw;
        }
    }

    internal Ragdoll CreateHumanoidRagdoll(RagdollSettings settings, ulong userData)
    {
        Ragdoll ragdoll = settings.CreateRagdoll(0, userData, _physicsSystem);
        if (ragdoll.IsNull())
            throw new InvalidOperationException("Jolt could not allocate the humanoid ragdoll.");
        return ragdoll;
    }

    private static Quaternion FromTo(Vector3 from, Vector3 to)
    {
        from = Vector3.Normalize(from);
        to = Vector3.Normalize(to);
        float dot = Math.Clamp(Vector3.Dot(from, to), -1f, 1f);
        if (dot > 0.999999f)
            return Quaternion.Identity;
        if (dot < -0.999999f)
        {
            Vector3 axis = Vector3.Cross(from, Vector3.UnitX);
            if (axis.LengthSquared() < 1e-6f)
                axis = Vector3.Cross(from, Vector3.UnitZ);
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.PI);
        }

        Vector3 cross = Vector3.Cross(from, to);
        return Quaternion.Normalize(new Quaternion(cross, 1f + dot));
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
        out float appliedHeight)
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
                default,
                default,
                _tempAllocator))
        {
            appliedHeight = previousHeight;
            return false;
        }

        character.SetInnerBodyShape(shape);

        // CharacterVirtual position is the capsule center. Move it by half the
        // height delta to keep the lower cap on the same terrain contact plane.
        float3 position = character.GetPosition();
        position.Y += (appliedHeight - previousHeight) * 0.5f;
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
