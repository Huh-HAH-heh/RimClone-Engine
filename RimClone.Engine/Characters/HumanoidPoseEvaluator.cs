using System.Numerics;

namespace RimClone.Engine.Characters;

/// <summary>
/// Rebuilds every local node transform from the imported BindPose, then
/// applies procedural posture, world-space foot targets and IK. glTF clips are
/// metadata only and are never sampled by the runtime pose path.
/// </summary>
internal sealed class HumanoidPoseEvaluator
{
    private readonly HumanoidRigAsset _rig;
    private readonly Matrix4x4[] _nodeWorldMatrices;
    private readonly Quaternion[] _nodeWorldRotations;
    private readonly Vector3[] _nodeScales;
    private readonly Quaternion[] _nodeLocalRotations;
    private readonly Vector3[] _nodeTranslations;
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
        _procedural = new ProceduralHumanoidAnimator(rig);
    }

    public Vector3 GetBindPoseBonePosition(HumanoidBone bone)
    {
        if (!_rig.TryGetBoneNodeIndex(bone, out int nodeIndex))
            return Vector3.Zero;

        Matrix4x4 matrix = _rig.GetBindPoseNodeWorldMatrix(nodeIndex);
        return new Vector3(matrix.M41, matrix.M42, matrix.M43);
    }

    public float GetFootSoleOffset(HumanoidBone foot)
    {
        float ankleY = GetBindPoseBonePosition(foot).Y;
        return MathF.Max(0f, ankleY - _rig.BindPoseMinY);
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
        float pelvisDropMeters,
        in SporeFootPose leftFoot,
        in SporeFootPose rightFoot,
        float bodyPitch,
        float bodyRoll,
        float gaitPhase,
        Vector3 lookTargetWorld,
        bool hasLookTarget,
        HumanoidHands hands,
        Vector3 interactionTargetWorld,
        bool hasInteractionTarget,
        Span<Matrix4x4> skinningMatrices,
        out Matrix4x4 leftHandSocketWorld,
        out Matrix4x4 rightHandSocketWorld)
    {
        ValidatePalette(skinningMatrices);
        pelvisDropMeters = Math.Clamp(
            float.IsFinite(pelvisDropMeters) ? pelvisDropMeters : 0f,
            -0.45f,
            0f);
        ReadOnlySpan<HumanoidRigNode> nodes = _rig.RigNodes;

        // Strict reset: no transforms from the previous frame or glTF clips
        // can leak into the current pose.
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
        bool reaching = hasInteractionTarget &&
                        Vector3.DistanceSquared(interactionTargetWorld, modelRootWorld) <= 2.2f * 2.2f;

        if (hasLookTarget)
        {
            Vector3 look = Vector3.Transform(lookTargetWorld - modelRootWorld, inverseYaw);
            if (look.LengthSquared() > 1e-5f)
            {
                float horizontal = MathF.Sqrt(look.X * look.X + look.Z * look.Z);
                lookYaw = Math.Clamp(MathF.Atan2(look.X, look.Z), -1.15f, 1.15f);
                lookPitch = Math.Clamp(
                    MathF.Atan2(look.Y, MathF.Max(horizontal, 1e-4f)),
                    -0.55f,
                    0.55f);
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
                pelvisDropMeters,
                bodyPitch,
                bodyRoll,
                lookYaw,
                lookPitch,
                gaitPhase,
                reaching);
        }

        RebuildWorldMatrices();

        // World-locked feet are converted once into rig-local coordinates here.
        // FABRIK and the skinning palette never receive absolute world positions.
        Matrix4x4 modelToWorld =
            Matrix4x4.CreateScale(modelScale) *
            Matrix4x4.CreateFromQuaternion(yawRotation) *
            Matrix4x4.CreateTranslation(modelRootWorld);
        if (!Matrix4x4.Invert(modelToWorld, out Matrix4x4 worldToModel))
            worldToModel = Matrix4x4.Identity;

        float leftFootOffset = GetFootSoleOffset(HumanoidBone.LeftFoot) * modelScale;
        float rightFootOffset = GetFootSoleOffset(HumanoidBone.RightFoot) * modelScale;
        Vector3 leftFootWorld = leftFoot.WorldPosition + leftFoot.WorldNormal * leftFootOffset;
        Vector3 rightFootWorld = rightFoot.WorldPosition + rightFoot.WorldNormal * rightFootOffset;
        Vector3 leftTarget = Vector3.Transform(leftFootWorld, worldToModel);
        Vector3 rightTarget = Vector3.Transform(rightFootWorld, worldToModel);
        Vector3 leftNormal = NormalizeOrUp(
            Vector3.TransformNormal(leftFoot.WorldNormal, worldToModel));
        Vector3 rightNormal = NormalizeOrUp(
            Vector3.TransformNormal(rightFoot.WorldNormal, worldToModel));

        SolveLeg(
            HumanoidBone.LeftUpLeg,
            HumanoidBone.LeftLeg,
            HumanoidBone.LeftFoot,
            HumanoidBone.LeftToeBase,
            leftTarget,
            leftNormal,
            Vector3.UnitZ);
        SolveLeg(
            HumanoidBone.RightUpLeg,
            HumanoidBone.RightLeg,
            HumanoidBone.RightFoot,
            HumanoidBone.RightToeBase,
            rightTarget,
            rightNormal,
            Vector3.UnitZ);

        if (reaching)
        {
            Vector3 reachTarget = Vector3.Transform(interactionTargetWorld, worldToModel);
            SolveArm(
                HumanoidHands.ActiveArmBone(hands.ActiveHand),
                HumanoidHands.ActiveForeArmBone(hands.ActiveHand),
                HumanoidHands.ActiveHandBone(hands.ActiveHand),
                reachTarget);
        }

        if (hands.HasTwoHandGrip &&
            _rig.TryGetBoneNodeIndex(
                HumanoidHands.ActiveHandBone(hands.ActiveHand),
                out int weaponHandNode))
        {
            HumanoidHandSide supportSide = hands.SupportHand;
            Vector3 weaponHand = NodePosition(weaponHandNode);
            // Xbot faces +Z in model space. The support hand meets the weapon
            // just ahead of the selected firing/grip hand.
            Vector3 foreGrip = weaponHand + Vector3.UnitZ * 0.24f - Vector3.UnitY * 0.025f;
            SolveArm(
                HumanoidHands.ActiveArmBone(supportSide),
                HumanoidHands.ActiveForeArmBone(supportSide),
                HumanoidHands.ActiveHandBone(supportSide),
                foreGrip);
        }

        WriteSkinMatrices(skinningMatrices);
        leftHandSocketWorld = GetHandSocketWorld(HumanoidBone.LeftHand, modelToWorld);
        rightHandSocketWorld = GetHandSocketWorld(HumanoidBone.RightHand, modelToWorld);
    }

    private void SolveLeg(
        HumanoidBone upperBone,
        HumanoidBone lowerBone,
        HumanoidBone footBone,
        HumanoidBone toeBone,
        Vector3 targetFoot,
        Vector3 targetNormal,
        Vector3 poleForward)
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

        SporeFabrikSolver.Solve(
            hip,
            knee,
            targetFoot,
            upperLength,
            lowerLength,
            poleForward,
            out Vector3 solvedKnee,
            out Vector3 solvedAnkle);

        SetBoneDirection(upperNode, lowerNode, solvedKnee);
        RebuildWorldMatrices();

        SetBoneDirection(lowerNode, footNode, solvedAnkle);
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
        float reach = Math.Clamp(
            distance,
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

    private Matrix4x4 GetHandSocketWorld(HumanoidBone bone, Matrix4x4 modelToWorld)
    {
        if (!_rig.TryGetBoneNodeIndex(bone, out int nodeIndex))
            return modelToWorld;
        return _nodeWorldMatrices[nodeIndex] * modelToWorld;
    }

    private void WriteSkinMatrices(Span<Matrix4x4> skinningMatrices)
    {
        ReadOnlySpan<int> jointNodeIndices = _rig.JointNodeIndices;
        ReadOnlySpan<Matrix4x4> inverseBinds = _rig.InverseBindMatrices;
        Matrix4x4 inverseRootWorld = _rig.InverseBindRootWorld;

        // Palette matrices are rig/model-local; instance world placement is
        // applied separately by SkinnedEntity.vert through HumanoidRenderInstance.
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
