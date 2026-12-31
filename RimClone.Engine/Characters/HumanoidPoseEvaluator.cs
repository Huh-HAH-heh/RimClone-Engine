using System.Numerics;
using Brutal.JoltApi;
using Brutal.Numerics;

namespace RimClone.Engine.Characters;

/// <summary>
/// Builds every pose from the imported bind pose. No glTF animation curve is
/// sampled at runtime; feet and limbs are solved from current world targets.
/// </summary>
internal sealed class HumanoidPoseEvaluator
{
    private readonly HumanoidRigAsset _rig;
    private readonly Matrix4x4[] _nodeWorldMatrices;
    private readonly Quaternion[] _nodeWorldRotations;
    private readonly Vector3[] _nodeScales;
    private readonly Quaternion[] _nodeLocalRotations;
    private readonly Vector3[] _nodeTranslations;
    private readonly int[] _nodeRagdollJoint;
    private readonly Matrix4x4[] _ragdollWorldMatrices;
    private readonly ProceduralHumanoidAnimator _procedural;

    public HumanoidPoseEvaluator(HumanoidRigAsset rig)
    {
        _rig = rig ?? throw new ArgumentNullException(nameof(rig));
        int nodeCount = rig.RigNodes.Length;
        _nodeWorldMatrices = new Matrix4x4[nodeCount];
        _nodeWorldRotations = new Quaternion[nodeCount];
        _nodeScales = new Vector3[nodeCount];
        _nodeLocalRotations = new Quaternion[nodeCount];
        _nodeTranslations = new Vector3[nodeCount];
        _nodeRagdollJoint = new int[nodeCount];
        Array.Fill(_nodeRagdollJoint, -1);
        _ragdollWorldMatrices = new Matrix4x4[SporeRagdollLayout.Bones.Length];
        _procedural = new ProceduralHumanoidAnimator(rig);

        for (int i = 0; i < SporeRagdollLayout.Bones.Length; i++)
            if (rig.TryGetBoneNodeIndex(SporeRagdollLayout.Bones[i], out int nodeIndex))
                _nodeRagdollJoint[nodeIndex] = i;
    }

    public Vector3 GetBindPoseBonePosition(HumanoidBone bone)
    {
        if (!_rig.TryGetBoneNodeIndex(bone, out int nodeIndex))
            return Vector3.Zero;
        Matrix4x4 matrix = _rig.GetBindPoseNodeWorldMatrix(nodeIndex);
        return new Vector3(matrix.M41, matrix.M42, matrix.M43);
    }

    public float GetLegLength(HumanoidBone upper, HumanoidBone lower, HumanoidBone foot)
    {
        Vector3 upperPosition = GetBindPoseBonePosition(upper);
        Vector3 lowerPosition = GetBindPoseBonePosition(lower);
        Vector3 footPosition = GetBindPoseBonePosition(foot);
        return Vector3.Distance(upperPosition, lowerPosition) +
               Vector3.Distance(lowerPosition, footPosition);
    }

    public void Evaluate(
        float stanceHeight,
        float lean,
        float modelScale,
        float yaw,
        Vector3 modelRootWorld,
        float pelvisOffsetMeters,
        in SporeFootPose leftFoot,
        in SporeFootPose rightFoot,
        float bodyPitch,
        float bodyRoll,
        float gaitPhase,
        Vector3 lookTargetWorld,
        bool hasLookTarget,
        Span<Matrix4x4> skinningMatrices)
    {
        ValidatePalette(skinningMatrices);
        ReadOnlySpan<HumanoidRigNode> nodes = _rig.RigNodes;

        for (int i = 0; i < nodes.Length; i++)
        {
            HumanoidRigNode node = nodes[i];
            _nodeScales[i] = node.BaseScale;
            _nodeLocalRotations[i] = node.BaseRotation;
            _nodeTranslations[i] = node.BaseTranslation;
        }

        Quaternion yawRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
        Quaternion inverseYaw = Quaternion.Inverse(yawRotation);
        float lookYaw = 0f;
        float lookPitch = 0f;
        bool reaching = false;
        if (hasLookTarget)
        {
            Vector3 look = Vector3.Transform(lookTargetWorld - modelRootWorld, inverseYaw);
            if (look.LengthSquared() > 1e-5f)
            {
                float horizontal = MathF.Sqrt(look.X * look.X + look.Z * look.Z);
                lookYaw = Math.Clamp(MathF.Atan2(look.X, look.Z), -1.15f, 1.15f);
                lookPitch = Math.Clamp(MathF.Atan2(look.Y, MathF.Max(horizontal, 1e-4f)), -0.55f, 0.55f);
                reaching = look.LengthSquared() <= 2.4f * 2.4f;
            }
        }

        for (int i = 0; i < nodes.Length; i++)
        {
            _procedural.Apply(
                i,
                ref _nodeLocalRotations[i],
                ref _nodeTranslations[i],
                stanceHeight,
                lean,
                modelScale,
                pelvisOffsetMeters,
                bodyPitch,
                bodyRoll,
                lookYaw,
                lookPitch,
                gaitPhase,
                reaching);
        }

        RebuildWorldMatrices();

        Matrix4x4 modelToWorld =
            Matrix4x4.CreateScale(modelScale) *
            Matrix4x4.CreateFromQuaternion(yawRotation) *
            Matrix4x4.CreateTranslation(modelRootWorld);
        if (!Matrix4x4.Invert(modelToWorld, out Matrix4x4 worldToModel))
            worldToModel = Matrix4x4.Identity;

        Vector3 leftTarget = Vector3.Transform(leftFoot.WorldPosition, worldToModel);
        Vector3 rightTarget = Vector3.Transform(rightFoot.WorldPosition, worldToModel);
        Vector3 leftNormal = NormalizeOrUp(Vector3.TransformNormal(leftFoot.WorldNormal, worldToModel));
        Vector3 rightNormal = NormalizeOrUp(Vector3.TransformNormal(rightFoot.WorldNormal, worldToModel));

        SolveLeg(
            HumanoidBone.LeftUpLeg,
            HumanoidBone.LeftLeg,
            HumanoidBone.LeftFoot,
            HumanoidBone.LeftToeBase,
            leftTarget,
            leftNormal);
        SolveLeg(
            HumanoidBone.RightUpLeg,
            HumanoidBone.RightLeg,
            HumanoidBone.RightFoot,
            HumanoidBone.RightToeBase,
            rightTarget,
            rightNormal);

        if (reaching)
        {
            Vector3 reachTarget = Vector3.Transform(lookTargetWorld, worldToModel);
            SolveArm(HumanoidBone.LeftArm, HumanoidBone.LeftForeArm, HumanoidBone.LeftHand,
                reachTarget + Vector3.UnitX * 0.08f);
            SolveArm(HumanoidBone.RightArm, HumanoidBone.RightForeArm, HumanoidBone.RightHand,
                reachTarget - Vector3.UnitX * 0.08f);
        }

        WriteSkinMatrices(skinningMatrices);
    }

    public void WriteRagdollPose(
        SkeletonPose pose,
        Vector3 modelRootWorld,
        float modelScale)
    {
        pose.SetRootOffset(new float3(modelRootWorld.X, modelRootWorld.Y, modelRootWorld.Z));
        ReadOnlySpan<HumanoidRigNode> nodes = _rig.RigNodes;

        for (int i = 0; i < SporeRagdollLayout.Bones.Length; i++)
        {
            HumanoidBone bone = SporeRagdollLayout.Bones[i];
            if (!_rig.TryGetBoneNodeIndex(bone, out int nodeIndex))
                throw new InvalidOperationException($"Ragdoll rig node {bone} is missing.");

            Matrix4x4 boneWorld = _nodeWorldMatrices[nodeIndex];
            int parentJoint = SporeRagdollLayout.Parents[i];
            Matrix4x4 local = boneWorld;
            if (parentJoint >= 0)
            {
                int parentNode = _rig.TryGetBoneNodeIndex(
                    SporeRagdollLayout.Bones[parentJoint], out int parentIndex)
                    ? parentIndex
                    : -1;
                if (parentNode >= 0 &&
                    Matrix4x4.Invert(_nodeWorldMatrices[parentNode], out Matrix4x4 inverseParent))
                    local = boneWorld * inverseParent;
            }

            if (!Matrix4x4.Decompose(
                    local,
                    out _,
                    out Quaternion rotation,
                    out Vector3 translation))
                throw new InvalidOperationException($"Could not convert {bone} pose for Jolt ragdoll.");

            var state = new SkeletalAnimation.JointState
            {
                Rotation = new floatQuat(rotation.X, rotation.Y, rotation.Z, rotation.W),
                Translation = new float3(
                    translation.X * modelScale,
                    translation.Y * modelScale,
                    translation.Z * modelScale)
            };
            pose.SetJoint(i, in state);
        }

        pose.CalculateJointMatrices();
    }

    public void EvaluateRagdoll(
        SkeletonPose pose,
        float modelScale,
        Span<Matrix4x4> skinningMatrices)
    {
        ValidatePalette(skinningMatrices);
        ReadOnlySpan<SkeletalAnimation.JointState> states = pose.GetJoints();
        if (states.Length < SporeRagdollLayout.Bones.Length)
            throw new InvalidOperationException(
                $"Jolt ragdoll pose has {states.Length} joints; expected {SporeRagdollLayout.Bones.Length}.");

        for (int i = 0; i < SporeRagdollLayout.Bones.Length; i++)
        {
            SkeletalAnimation.JointState state = states[i];
            Quaternion rotation = new(
                state.Rotation.X,
                state.Rotation.Y,
                state.Rotation.Z,
                state.Rotation.W);
            Vector3 translation = new(
                state.Translation.X / MathF.Max(modelScale, 1e-5f),
                state.Translation.Y / MathF.Max(modelScale, 1e-5f),
                state.Translation.Z / MathF.Max(modelScale, 1e-5f));

            Matrix4x4 local =
                Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(rotation)) *
                Matrix4x4.CreateTranslation(translation);
            int parent = SporeRagdollLayout.Parents[i];
            _ragdollWorldMatrices[i] = parent >= 0
                ? local * _ragdollWorldMatrices[parent]
                : local;
        }

        ReadOnlySpan<HumanoidRigNode> nodes = _rig.RigNodes;
        for (int order = 0; order < _rig.NodeEvaluationOrder.Length; order++)
        {
            int nodeIndex = _rig.NodeEvaluationOrder[order];
            HumanoidRigNode node = nodes[nodeIndex];
            int ragdollJoint = _nodeRagdollJoint[nodeIndex];

            if (ragdollJoint >= 0)
            {
                Matrix4x4 desiredWorld = _ragdollWorldMatrices[ragdollJoint];
                Matrix4x4 local = desiredWorld;
                if (node.ParentIndex >= 0 &&
                    Matrix4x4.Invert(_nodeWorldMatrices[node.ParentIndex], out Matrix4x4 inverseParent))
                    local = desiredWorld * inverseParent;

                if (!Matrix4x4.Decompose(
                        local,
                        out _nodeScales[nodeIndex],
                        out _nodeLocalRotations[nodeIndex],
                        out _nodeTranslations[nodeIndex]))
                {
                    _nodeScales[nodeIndex] = node.BaseScale;
                    _nodeLocalRotations[nodeIndex] = node.BaseRotation;
                    _nodeTranslations[nodeIndex] = node.BaseTranslation;
                }
            }
            else
            {
                _nodeScales[nodeIndex] = node.BaseScale;
                _nodeLocalRotations[nodeIndex] = node.BaseRotation;
                _nodeTranslations[nodeIndex] = node.BaseTranslation;
            }

            Matrix4x4 localMatrix =
                Matrix4x4.CreateScale(_nodeScales[nodeIndex]) *
                Matrix4x4.CreateFromQuaternion(_nodeLocalRotations[nodeIndex]) *
                Matrix4x4.CreateTranslation(_nodeTranslations[nodeIndex]);
            _nodeWorldMatrices[nodeIndex] = node.ParentIndex >= 0
                ? localMatrix * _nodeWorldMatrices[node.ParentIndex]
                : localMatrix;
            _nodeWorldRotations[nodeIndex] = node.ParentIndex >= 0
                ? Quaternion.Normalize(_nodeWorldRotations[node.ParentIndex] * _nodeLocalRotations[nodeIndex])
                : Quaternion.Normalize(_nodeLocalRotations[nodeIndex]);
        }

        WriteSkinMatrices(skinningMatrices);
    }

    private void SolveLeg(
        HumanoidBone upperBone,
        HumanoidBone lowerBone,
        HumanoidBone footBone,
        HumanoidBone toeBone,
        Vector3 targetFoot,
        Vector3 targetNormal)
    {
        if (!_rig.TryGetBoneNodeIndex(upperBone, out int upperNode) ||
            !_rig.TryGetBoneNodeIndex(lowerBone, out int lowerNode) ||
            !_rig.TryGetBoneNodeIndex(footBone, out int footNode))
            return;

        Vector3 hip = NodePosition(upperNode);
        Vector3 knee = NodePosition(lowerNode);
        Vector3 ankle = NodePosition(footNode);
        float upperLength = Vector3.Distance(hip, knee);
        float lowerLength = Vector3.Distance(knee, ankle);
        if (upperLength < 1e-4f || lowerLength < 1e-4f)
            return;

        Vector3 toFoot = targetFoot - hip;
        float distance = toFoot.Length();
        if (distance < 1e-5f)
            return;

        Vector3 direction = toFoot / distance;
        float minReach = MathF.Abs(upperLength - lowerLength) + 1e-4f;
        float maxReach = upperLength + lowerLength;
        float reach = Math.Clamp(distance, minReach, maxReach);
        Vector3 effectiveFoot = hip + direction * reach;
        float along = (upperLength * upperLength - lowerLength * lowerLength +
                       reach * reach) / (2f * reach);
        float height = MathF.Sqrt(MathF.Max(0f, upperLength * upperLength - along * along));

        Vector3 projectedKnee = hip + direction * Vector3.Dot(knee - hip, direction);
        Vector3 pole = knee - projectedKnee;
        if (pole.LengthSquared() < 1e-6f)
        {
            pole = Vector3.Cross(direction, Vector3.UnitZ);
            if (pole.LengthSquared() < 1e-6f)
                pole = Vector3.Cross(direction, Vector3.UnitX);
        }
        pole = Vector3.Normalize(pole);
        Vector3 kneeTarget = hip + direction * along + pole * height;

        SetBoneDirection(upperNode, lowerNode, kneeTarget);
        RebuildWorldMatrices();

        SetBoneDirection(lowerNode, footNode, effectiveFoot);
        RebuildWorldMatrices();

        SetNodeUp(footNode, targetNormal);
        RebuildWorldMatrices();

        if (toeBone != HumanoidBone.Count &&
            _rig.TryGetBoneNodeIndex(toeBone, out int toeNode))
        {
            SetNodeUp(toeNode, targetNormal);
            RebuildWorldMatrices();
        }
    }

    private void SolveArm(
        HumanoidBone upperBone,
        HumanoidBone lowerBone,
        HumanoidBone handBone,
        Vector3 targetHand)
    {
        if (!_rig.TryGetBoneNodeIndex(upperBone, out int upperNode) ||
            !_rig.TryGetBoneNodeIndex(lowerBone, out int lowerNode) ||
            !_rig.TryGetBoneNodeIndex(handBone, out int handNode))
            return;

        Vector3 shoulder = NodePosition(upperNode);
        Vector3 elbow = NodePosition(lowerNode);
        Vector3 wrist = NodePosition(handNode);
        float upperLength = Vector3.Distance(shoulder, elbow);
        float lowerLength = Vector3.Distance(elbow, wrist);
        if (upperLength < 1e-4f || lowerLength < 1e-4f)
            return;

        Vector3 toTarget = targetHand - shoulder;
        float distance = toTarget.Length();
        if (distance < 1e-5f)
            return;

        Vector3 direction = toTarget / distance;
        float reach = Math.Clamp(distance,
            MathF.Abs(upperLength - lowerLength) + 1e-4f,
            upperLength + lowerLength);
        Vector3 effectiveTarget = shoulder + direction * reach;
        float along = (upperLength * upperLength - lowerLength * lowerLength +
                       reach * reach) / (2f * reach);
        float height = MathF.Sqrt(MathF.Max(0f, upperLength * upperLength - along * along));
        Vector3 projectedElbow = shoulder + direction * Vector3.Dot(elbow - shoulder, direction);
        Vector3 pole = elbow - projectedElbow;
        if (pole.LengthSquared() < 1e-6f)
            pole = Vector3.Cross(direction, Vector3.UnitY);
        if (pole.LengthSquared() < 1e-6f)
            pole = Vector3.UnitX;
        pole = Vector3.Normalize(pole);
        Vector3 elbowTarget = shoulder + direction * along + pole * height;

        SetBoneDirection(upperNode, lowerNode, elbowTarget);
        RebuildWorldMatrices();
        SetBoneDirection(lowerNode, handNode, effectiveTarget);
        RebuildWorldMatrices();
    }

    private void SetBoneDirection(int boneNode, int childNode, Vector3 targetChild)
    {
        Vector3 start = NodePosition(boneNode);
        Vector3 current = NodePosition(childNode) - start;
        Vector3 desired = targetChild - start;
        if (current.LengthSquared() < 1e-8f || desired.LengthSquared() < 1e-8f)
            return;

        Quaternion delta = FromTo(current, desired);
        Quaternion desiredWorld = Quaternion.Normalize(delta * _nodeWorldRotations[boneNode]);
        int parentNode = _rig.GetNodeParentIndex(boneNode);
        Quaternion parentWorld = parentNode >= 0
            ? _nodeWorldRotations[parentNode]
            : Quaternion.Identity;
        _nodeLocalRotations[boneNode] = Quaternion.Normalize(
            Quaternion.Inverse(parentWorld) * desiredWorld);
    }

    private void SetNodeUp(int nodeIndex, Vector3 desiredUp)
    {
        Vector3 currentUp = Vector3.Transform(Vector3.UnitY, _nodeWorldRotations[nodeIndex]);
        Quaternion delta = FromTo(currentUp, desiredUp);
        Quaternion desiredWorld = Quaternion.Normalize(delta * _nodeWorldRotations[nodeIndex]);
        int parentNode = _rig.GetNodeParentIndex(nodeIndex);
        Quaternion parentWorld = parentNode >= 0
            ? _nodeWorldRotations[parentNode]
            : Quaternion.Identity;
        _nodeLocalRotations[nodeIndex] = Quaternion.Normalize(
            Quaternion.Inverse(parentWorld) * desiredWorld);
    }

    private void RebuildWorldMatrices()
    {
        ReadOnlySpan<HumanoidRigNode> nodes = _rig.RigNodes;
        ReadOnlySpan<int> order = _rig.NodeEvaluationOrder;
        for (int i = 0; i < order.Length; i++)
        {
            int nodeIndex = order[i];
            HumanoidRigNode node = nodes[nodeIndex];
            Matrix4x4 local =
                Matrix4x4.CreateScale(_nodeScales[nodeIndex]) *
                Matrix4x4.CreateFromQuaternion(_nodeLocalRotations[nodeIndex]) *
                Matrix4x4.CreateTranslation(_nodeTranslations[nodeIndex]);
            _nodeWorldMatrices[nodeIndex] = node.ParentIndex >= 0
                ? local * _nodeWorldMatrices[node.ParentIndex]
                : local;
            _nodeWorldRotations[nodeIndex] = node.ParentIndex >= 0
                ? Quaternion.Normalize(_nodeWorldRotations[node.ParentIndex] * _nodeLocalRotations[nodeIndex])
                : Quaternion.Normalize(_nodeLocalRotations[nodeIndex]);
        }
    }

    private Vector3 NodePosition(int nodeIndex)
    {
        Matrix4x4 matrix = _nodeWorldMatrices[nodeIndex];
        return new Vector3(matrix.M41, matrix.M42, matrix.M43);
    }

    private void WriteSkinMatrices(Span<Matrix4x4> skinningMatrices)
    {
        ReadOnlySpan<int> jointNodeIndices = _rig.JointNodeIndices;
        ReadOnlySpan<Matrix4x4> inverseBinds = _rig.InverseBindMatrices;
        Matrix4x4 inverseRootWorld = _rig.InverseBindRootWorld;
        for (int i = 0; i < _rig.JointCount; i++)
        {
            Matrix4x4 jointWorld = _nodeWorldMatrices[jointNodeIndices[i]];
            skinningMatrices[i] =
                inverseBinds[i] *
                jointWorld *
                inverseRootWorld;
        }
    }

    private void ValidatePalette(Span<Matrix4x4> skinningMatrices)
    {
        if (skinningMatrices.Length < _rig.JointCount)
            throw new ArgumentException(
                $"Skin matrix span has {skinningMatrices.Length} entries; rig requires {_rig.JointCount}.",
                nameof(skinningMatrices));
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

    private static Vector3 NormalizeOrUp(Vector3 value) =>
        value.LengthSquared() > 1e-8f &&
        float.IsFinite(value.X) &&
        float.IsFinite(value.Y) &&
        float.IsFinite(value.Z)
            ? Vector3.Normalize(value)
            : Vector3.UnitY;
}
