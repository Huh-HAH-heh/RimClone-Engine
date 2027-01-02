using System.Numerics;

namespace RimClone.Engine.Characters;

/// <summary>
/// Rebuilds the SS3D bind pose, applies procedural posture and limb motion,
/// then solves both legs analytically in sagittal Forward-Up planes.
/// </summary>
internal sealed class HumanoidPoseEvaluator
{
    private readonly HumanoidRigAsset _rig;
    private readonly Matrix4x4[] _nodeWorldMatrices;
    private readonly Quaternion[] _nodeWorldRotations;
    private readonly Quaternion[] _bindPoseWorldRotations;
    private readonly Vector3[] _nodeScales;
    private readonly Quaternion[] _nodeLocalRotations;
    private readonly Vector3[] _nodeTranslations;
    private readonly float _leftFootSoleOffset;
    private readonly float _rightFootSoleOffset;
    private readonly VerletBoneBinding[] _verletBindings;
    private readonly ProceduralHumanoidAnimator _procedural;

    public HumanoidPoseEvaluator(HumanoidRigAsset rig)
    {
        _rig = rig ?? throw new ArgumentNullException(nameof(rig));
        int nodeCount = rig.RigNodes.Length;
        _nodeWorldMatrices = new Matrix4x4[nodeCount];
        _nodeWorldRotations = new Quaternion[nodeCount];
        _bindPoseWorldRotations = new Quaternion[nodeCount];
        _nodeScales = new Vector3[nodeCount];
        for (int i = 0; i < nodeCount; i++)
        {
            if (Matrix4x4.Decompose(
                    rig.GetBindPoseNodeWorldMatrix(i),
                    out _,
                    out Quaternion bindWorldRotation,
                    out _))
                _bindPoseWorldRotations[i] = Quaternion.Normalize(bindWorldRotation);
            else
                _bindPoseWorldRotations[i] = rig.RigNodes[i].BaseRotation;
        }
        _nodeLocalRotations = new Quaternion[nodeCount];
        _nodeTranslations = new Vector3[nodeCount];
        ReadOnlySpan<VerletBoneSegment> segments =
        [
            new(HumanoidBone.Hips, HumanoidBone.Spine2, 0, 1),
            new(HumanoidBone.Spine2, HumanoidBone.Head, 1, 2),
            new(HumanoidBone.LeftArm, HumanoidBone.LeftForeArm, 3, 4),
            new(HumanoidBone.LeftForeArm, HumanoidBone.LeftHand, 4, 5),
            new(HumanoidBone.RightArm, HumanoidBone.RightForeArm, 6, 7),
            new(HumanoidBone.RightForeArm, HumanoidBone.RightHand, 7, 8),
            new(HumanoidBone.LeftUpLeg, HumanoidBone.LeftLeg, 9, 10),
            new(HumanoidBone.LeftLeg, HumanoidBone.LeftFoot, 10, 11),
            new(HumanoidBone.RightUpLeg, HumanoidBone.RightLeg, 12, 13),
            new(HumanoidBone.RightLeg, HumanoidBone.RightFoot, 13, 14)
        ];
        _verletBindings = new VerletBoneBinding[segments.Length];
        for (int i = 0; i < segments.Length; i++)
        {
            VerletBoneSegment segment = segments[i];
            if (!rig.TryGetBoneNodeIndex(segment.Bone, out int nodeIndex))
            {
                _verletBindings[i] = new VerletBoneBinding(
                    -1, -1, segment.StartNode, segment.EndNode,
                    Vector3.UnitY, Quaternion.Identity);
                continue;
            }

            Vector3 bindDirection =
                GetBindPoseBonePosition(segment.ChildBone) -
                GetBindPoseBonePosition(segment.Bone);
            _verletBindings[i] = new VerletBoneBinding(
                nodeIndex,
                rig.GetNodeParentIndex(nodeIndex),
                segment.StartNode,
                segment.EndNode,
                NormalizeOr(bindDirection, Vector3.UnitY),
                _bindPoseWorldRotations[nodeIndex]);
        }
        _leftFootSoleOffset = MathF.Max(
            0f, GetBindPoseBonePosition(HumanoidBone.LeftFoot).Y - rig.BindPoseMinY);
        _rightFootSoleOffset = MathF.Max(
            0f, GetBindPoseBonePosition(HumanoidBone.RightFoot).Y - rig.BindPoseMinY);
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
        Quaternion bodyRotation,
        Vector3 modelRootWorld,
        float pelvisDropMeters,
        float pelvisLateralOffsetMeters,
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
        float actualSpeed,
        float idleBreathPhase,
        float maxLegLength,
        bool solveFootIk,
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

        // Always start from the imported SS3D BindPose. Both arms are lowered
        // by the procedural animator before node matrices are rebuilt.
        for (int i = 0; i < nodes.Length; i++)
        {
            HumanoidRigNode node = nodes[i];
            _nodeScales[i] = node.BaseScale;
            _nodeLocalRotations[i] = node.BaseRotation;
            _nodeTranslations[i] = node.BaseTranslation;
        }


        Quaternion yawRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
        bodyRotation = bodyRotation.LengthSquared() > 1e-6f
            ? Quaternion.Normalize(bodyRotation)
            : yawRotation;
        Quaternion inverseYaw = Quaternion.Inverse(bodyRotation);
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
                pelvisLateralOffsetMeters,
                bodyPitch,
                bodyRoll,
                lookYaw,
                lookPitch,
                gaitPhase,
                actualSpeed,
                idleBreathPhase,
                reaching);
        }

        RebuildWorldMatrices();

        // Foothold-corrected sagittal IK owns visible legs; contacts stay terrain-driven.
        Matrix4x4 modelToWorld =
            Matrix4x4.CreateScale(modelScale) *
            Matrix4x4.CreateFromQuaternion(bodyRotation) *
            Matrix4x4.CreateTranslation(modelRootWorld);
        if (!Matrix4x4.Invert(modelToWorld, out Matrix4x4 worldToModel))
            worldToModel = Matrix4x4.Identity;

        Vector3 bodyUpWorld = Vector3.Transform(Vector3.UnitY, bodyRotation);
        float leftFootOffset = _leftFootSoleOffset * modelScale;
        float rightFootOffset = _rightFootSoleOffset * modelScale;
        Vector3 leftFootWorld =
            leftFoot.WorldPosition + bodyUpWorld * leftFootOffset;
        Vector3 rightFootWorld =
            rightFoot.WorldPosition + bodyUpWorld * rightFootOffset;
        Vector3 leftTarget = Vector3.Transform(leftFootWorld, worldToModel);
        Vector3 rightTarget = Vector3.Transform(rightFootWorld, worldToModel);
        Vector3 leftNormal = NormalizeOrUp(
            Vector3.TransformNormal(leftFoot.WorldNormal, worldToModel));
        Vector3 rightNormal = NormalizeOrUp(
            Vector3.TransformNormal(rightFoot.WorldNormal, worldToModel));

        if (solveFootIk)
        {
            Vector3 forwardModel = NormalizeOr(
                Vector3.TransformNormal(
                    Vector3.Transform(Vector3.UnitZ, bodyRotation), worldToModel),
                Vector3.UnitZ);
            Vector3 upModel = NormalizeOr(
                Vector3.TransformNormal(bodyUpWorld, worldToModel),
                Vector3.UnitY);

            if (leftFoot.SupportContact.IsValid || leftFoot.StepTargetContact.IsValid)
                SolveLeg(
                    HumanoidBone.LeftUpLeg, HumanoidBone.LeftLeg, HumanoidBone.LeftFoot,
                    leftTarget, leftNormal, forwardModel, upModel, maxLegLength,
                    leftFoot.IsSwinging);

            if (rightFoot.SupportContact.IsValid || rightFoot.StepTargetContact.IsValid)
                SolveLeg(
                    HumanoidBone.RightUpLeg, HumanoidBone.RightLeg, HumanoidBone.RightFoot,
                    rightTarget, rightNormal, forwardModel, upModel, maxLegLength,
                    rightFoot.IsSwinging);
        }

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
            // SS3D faces +Z in model space. The support hand meets the weapon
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

    public Vector3 GetBoneWorldPosition(
        HumanoidBone bone,
        Vector3 modelRootWorld,
        float modelScale,
        Quaternion bodyRotation)
    {
        if (!_rig.TryGetBoneNodeIndex(bone, out int nodeIndex))
            return modelRootWorld;

        Matrix4x4 modelToWorld =
            Matrix4x4.CreateScale(modelScale) *
            Matrix4x4.CreateFromQuaternion(bodyRotation) *
            Matrix4x4.CreateTranslation(modelRootWorld);
        Matrix4x4 world = _nodeWorldMatrices[nodeIndex] * modelToWorld;
        return new Vector3(world.M41, world.M42, world.M43);
    }

    public Matrix4x4 GetBoneWorldMatrix(
        HumanoidBone bone,
        Vector3 modelRootWorld,
        float modelScale,
        Quaternion bodyRotation)
    {
        if (!_rig.TryGetBoneNodeIndex(bone, out int nodeIndex))
            return Matrix4x4.Identity;

        Matrix4x4 modelToWorld =
            Matrix4x4.CreateScale(modelScale) *
            Matrix4x4.CreateFromQuaternion(bodyRotation) *
            Matrix4x4.CreateTranslation(modelRootWorld);
        return _nodeWorldMatrices[nodeIndex] * modelToWorld;
    }

    public void ApplyVerletRagdollPose(
        VerletSdfRagdollSolver ragdoll,
        Vector3 modelRootWorld,
        float modelScale,
        Quaternion bodyRotation,
        Span<Matrix4x4> skinningMatrices,
        out Matrix4x4 leftHandSocketWorld,
        out Matrix4x4 rightHandSocketWorld)
    {
        ArgumentNullException.ThrowIfNull(ragdoll);
        if (!ragdoll.IsInitialized)
            throw new ArgumentException("Verlet ragdoll has not been initialized.", nameof(ragdoll));
        ValidatePalette(skinningMatrices);

        ReadOnlySpan<HumanoidRigNode> nodes = _rig.RigNodes;
        for (int i = 0; i < nodes.Length; i++)
        {
            _nodeScales[i] = nodes[i].BaseScale;
            _nodeLocalRotations[i] = nodes[i].BaseRotation;
            _nodeTranslations[i] = nodes[i].BaseTranslation;
        }

        bodyRotation = bodyRotation.LengthSquared() > 1e-6f
            ? Quaternion.Normalize(bodyRotation)
            : Quaternion.Identity;
        Matrix4x4 modelToWorld =
            Matrix4x4.CreateScale(modelScale) *
            Matrix4x4.CreateFromQuaternion(bodyRotation) *
            Matrix4x4.CreateTranslation(modelRootWorld);
        if (!Matrix4x4.Invert(modelToWorld, out Matrix4x4 worldToModel))
            worldToModel = Matrix4x4.Identity;

        Span<Vector3> localPositions = stackalloc Vector3[VerletSdfRagdollSolver.NodeCount];
        ReadOnlySpan<VerletNode> particles = ragdoll.Nodes;
        for (int i = 0; i < localPositions.Length; i++)
            localPositions[i] = Vector3.Transform(particles[i].Position, worldToModel);

        Vector3 torsoUp = NormalizeOr(
            localPositions[1] - localPositions[0],
            Vector3.UnitY);
        Vector3 torsoRight =
            (localPositions[6] - localPositions[3]) +
            (localPositions[12] - localPositions[9]) * 0.65f;
        torsoRight -= torsoUp * Vector3.Dot(torsoRight, torsoUp);
        torsoRight = NormalizeOr(torsoRight, Vector3.UnitX);
        // The live particle geometry defines the full torso orientation.
        // Never align it to BindPose/spawn forward: a fallen body may face
        // either side of the original spawn direction.
        Vector3 torsoForward = NormalizeOr(
            Vector3.Cross(torsoUp, torsoRight),
            Vector3.UnitZ);

        // Build BindPose parent transforms first. Hips is the only joint whose
        // translation follows the particle graph; child offsets remain intact.
        RebuildWorldMatrices();
        if (_rig.TryGetBoneNodeIndex(HumanoidBone.Hips, out int hipsNodeIndex))
        {
            int hipsParentIndex = _rig.GetNodeParentIndex(hipsNodeIndex);
            Vector3 hipsTranslation = localPositions[0];
            if (hipsParentIndex >= 0)
            {
                if (!Matrix4x4.Invert(
                        _nodeWorldMatrices[hipsParentIndex],
                        out Matrix4x4 inverseParent))
                    throw new InvalidOperationException(
                        "Humanoid Hips parent transform is not invertible.");
                hipsTranslation = Vector3.Transform(hipsTranslation, inverseParent);
            }

            _nodeTranslations[hipsNodeIndex] = hipsTranslation;
        }
        RebuildWorldMatrices();

        for (int i = 0; i < _verletBindings.Length; i++)
        {
            VerletBoneBinding binding = _verletBindings[i];
            if (binding.NodeIndex < 0)
                continue;

            Vector3 currentDirection =
                localPositions[binding.EndNode] - localPositions[binding.StartNode];
            if (currentDirection.LengthSquared() < 1e-8f)
                continue;

            Vector3 limbRollReference = ResolveLimbBendReference(
                binding.StartNode,
                binding.EndNode,
                localPositions,
                torsoForward);
            Quaternion desiredWorldRotation = AlignBoneWithTorsoFrame(
                binding.BindDirection,
                currentDirection,
                binding.BindWorldRotation,
                limbRollReference,
                torsoUp,
                torsoRight);
            Quaternion parentWorldRotation = binding.ParentNode >= 0
                ? _nodeWorldRotations[binding.ParentNode]
                : Quaternion.Identity;
            _nodeLocalRotations[binding.NodeIndex] = Quaternion.Normalize(
                Quaternion.Inverse(parentWorldRotation) * desiredWorldRotation);
            RebuildWorldMatrices();
        }

        // Auxiliary joints retain their clean BindPose rotations. Shoulder
        // and finger nodes are not part of _verletBindings and remain untouched.
        RestoreBindLocalRotation(HumanoidBone.LeftShoulder);
        RestoreBindLocalRotation(HumanoidBone.RightShoulder);
        RestoreBindLocalRotation(HumanoidBone.LeftHand);
        RestoreBindLocalRotation(HumanoidBone.RightHand);
        RestoreBindLocalRotation(HumanoidBone.LeftFoot);
        RestoreBindLocalRotation(HumanoidBone.RightFoot);
        RestoreBindLocalRotation(HumanoidBone.LeftToeBase);
        RestoreBindLocalRotation(HumanoidBone.RightToeBase);
        RebuildWorldMatrices();
        WriteSkinMatrices(skinningMatrices);

        leftHandSocketWorld = GetHandSocketWorld(HumanoidBone.LeftHand, modelToWorld);
        rightHandSocketWorld = GetHandSocketWorld(HumanoidBone.RightHand, modelToWorld);
    }

    private void RestoreBindLocalRotation(HumanoidBone bone)
    {
        if (_rig.TryGetBoneNodeIndex(bone, out int nodeIndex))
            _nodeLocalRotations[nodeIndex] = _rig.RigNodes[nodeIndex].BaseRotation;
    }

    private void SolveLeg(
        HumanoidBone upperBone,
        HumanoidBone lowerBone,
        HumanoidBone footBone,
        Vector3 targetFoot,
        Vector3 targetNormal,
        Vector3 forwardModel,
        Vector3 upModel,
        float maxLegLength,
        bool isSwinging)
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

        // Each leg is solved in its own Forward-Up sagittal slice.
        Vector3 planeNormal = NormalizeOr(
            Vector3.Cross(forwardModel, upModel),
            Vector3.UnitX);
        Vector3 hipToTarget = targetFoot - hip;
        hipToTarget -= planeNormal * Vector3.Dot(hipToTarget, planeNormal);

        float thighReach = MathF.Max(
            0.05f, maxLegLength * (isSwinging ? 0.88f : 0.96f));
        float targetLengthSquared = hipToTarget.LengthSquared();
        if (targetLengthSquared > thighReach * thighReach)
            hipToTarget *= thighReach / MathF.Sqrt(targetLengthSquared);

        float distance = hipToTarget.Length();
        if (distance < 1e-5f)
            return;

        float minimumReach = MathF.Abs(upperLength - lowerLength) + 1e-4f;
        float maximumReach = MathF.Min(
            (upperLength + lowerLength) * 0.96f,
            thighReach);
        float reach = Math.Clamp(
            distance, minimumReach, MathF.Max(minimumReach, maximumReach));
        Vector3 axis = hipToTarget / distance;

        Vector3 sagittalBend = NormalizeOr(
            Vector3.Cross(planeNormal, axis),
            forwardModel);
        if (Vector3.Dot(sagittalBend, forwardModel) < 0f)
            sagittalBend = -sagittalBend;

        float along = (
            upperLength * upperLength -
            lowerLength * lowerLength +
            reach * reach) / (2f * reach);
        float bendHeight = MathF.Sqrt(MathF.Max(
            0f, upperLength * upperLength - along * along));
        Vector3 solvedKnee = hip + axis * along + sagittalBend * bendHeight;
        Vector3 solvedAnkle = hip + axis * reach;

        SetBoneDirection(upperNode, lowerNode, solvedKnee);
        RebuildWorldMatrices();
        SetBoneDirection(lowerNode, footNode, solvedAnkle);
        RebuildWorldMatrices();
        SetFootBindPoseTilt(footNode, targetNormal);
        RebuildWorldMatrices();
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

    private static Vector3 ResolveLimbBendReference(
        int startNode,
        int endNode,
        ReadOnlySpan<Vector3> positions,
        Vector3 torsoForward)
    {
        int upperStart;
        int joint;
        int lowerEnd;
        if ((startNode == 3 && endNode == 4) || (startNode == 4 && endNode == 5))
        {
            upperStart = 3;
            joint = 4;
            lowerEnd = 5;
        }
        else if ((startNode == 6 && endNode == 7) || (startNode == 7 && endNode == 8))
        {
            upperStart = 6;
            joint = 7;
            lowerEnd = 8;
        }
        else if ((startNode == 9 && endNode == 10) || (startNode == 10 && endNode == 11))
        {
            upperStart = 9;
            joint = 10;
            lowerEnd = 11;
        }
        else if ((startNode == 12 && endNode == 13) || (startNode == 13 && endNode == 14))
        {
            upperStart = 12;
            joint = 13;
            lowerEnd = 14;
        }
        else
        {
            return torsoForward;
        }

        Vector3 upperDirection = NormalizeOr(
            positions[joint] - positions[upperStart],
            Vector3.UnitY);
        Vector3 lowerDirection = NormalizeOr(
            positions[lowerEnd] - positions[joint],
            upperDirection);
        Vector3 bendNormal = Vector3.Cross(upperDirection, lowerDirection);
        float bendLengthSquared = bendNormal.LengthSquared();
        return float.IsFinite(bendLengthSquared) && bendLengthSquared > 0.06f
            ? bendNormal / MathF.Sqrt(bendLengthSquared)
            : torsoForward;
    }

    private static Quaternion AlignBoneWithTorsoFrame(
        Vector3 bindDirection,
        Vector3 currentDirection,
        Quaternion bindWorldRotation,
        Vector3 rollReference,
        Vector3 torsoUp,
        Vector3 torsoRight)
    {
        Vector3 from = NormalizeOr(bindDirection, Vector3.UnitY);
        Vector3 to = NormalizeOr(currentDirection, from);
        Quaternion swing = FromTo(from, to);

        Vector3 sourceReference;
        Vector3 targetReference;
        if (!TryProjectRollReference(
                Vector3.Transform(Vector3.UnitZ, bindWorldRotation),
                rollReference, from, to,
                out sourceReference, out targetReference) &&
            !TryProjectRollReference(
                Vector3.Transform(Vector3.UnitY, bindWorldRotation),
                torsoUp, from, to,
                out sourceReference, out targetReference) &&
            !TryProjectRollReference(
                Vector3.Transform(Vector3.UnitX, bindWorldRotation),
                torsoRight, from, to,
                out sourceReference, out targetReference))
        {
            return Quaternion.Normalize(swing * bindWorldRotation);
        }

        Vector3 alignedReference = NormalizeOr(
            Vector3.Transform(sourceReference, swing),
            targetReference);
        float sin = Vector3.Dot(to, Vector3.Cross(alignedReference, targetReference));
        float cos = Math.Clamp(Vector3.Dot(alignedReference, targetReference), -1f, 1f);
        Quaternion roll = Quaternion.CreateFromAxisAngle(to, MathF.Atan2(sin, cos));
        return Quaternion.Normalize(roll * swing * bindWorldRotation);
    }

    private static bool TryProjectRollReference(
        Vector3 sourceReference,
        Vector3 targetReference,
        Vector3 sourceDirection,
        Vector3 targetDirection,
        out Vector3 sourceProjected,
        out Vector3 targetProjected)
    {
        sourceProjected = sourceReference -
            sourceDirection * Vector3.Dot(sourceReference, sourceDirection);
        targetProjected = targetReference -
            targetDirection * Vector3.Dot(targetReference, targetDirection);

        float sourceLengthSquared = sourceProjected.LengthSquared();
        float targetLengthSquared = targetProjected.LengthSquared();
        if (!float.IsFinite(sourceLengthSquared) ||
            !float.IsFinite(targetLengthSquared) ||
            sourceLengthSquared <= 1e-6f ||
            targetLengthSquared <= 1e-6f)
            return false;

        sourceProjected /= MathF.Sqrt(sourceLengthSquared);
        targetProjected /= MathF.Sqrt(targetLengthSquared);
        return true;
    }

    private readonly record struct VerletBoneSegment(
        HumanoidBone Bone, HumanoidBone ChildBone, int StartNode, int EndNode);

    private readonly record struct VerletBoneBinding(
        int NodeIndex, int ParentNode, int StartNode, int EndNode,
        Vector3 BindDirection, Quaternion BindWorldRotation);

    private static Vector3 NormalizeOr(Vector3 value, Vector3 fallback)
    {
        float lengthSquared = value.LengthSquared();
        if (float.IsFinite(lengthSquared) && lengthSquared > 1e-10f)
            return value / MathF.Sqrt(lengthSquared);
        float fallbackLengthSquared = fallback.LengthSquared();
        if (float.IsFinite(fallbackLengthSquared) && fallbackLengthSquared > 1e-10f)
            return fallback / MathF.Sqrt(fallbackLengthSquared);
        return Vector3.UnitY;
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

    private void SetFootBindPoseTilt(int nodeIndex, Vector3 desiredNormal)
    {
        // Preserve the imported ankle yaw/twist; apply only the minimal normal tilt.
        Quaternion tilt = FromTo(Vector3.UnitY, NormalizeOrUp(desiredNormal));
        Quaternion desiredWorld = Quaternion.Normalize(
            tilt * _bindPoseWorldRotations[nodeIndex]);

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
