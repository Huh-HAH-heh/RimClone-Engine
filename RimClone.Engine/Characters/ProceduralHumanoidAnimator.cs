using System.Numerics;

namespace RimClone.Engine.Characters;

/// <summary>
/// Adds stance, lean, look and inertial offsets to a bind-pose skeleton.
/// Arms are lowered relative to the imported T-pose, while gait adds a
/// counter-swing around each arm's bind-pose-derived swing axis.
/// </summary>
internal sealed class ProceduralHumanoidAnimator
{
    private const float ArmDropRadians = 68f * (MathF.PI / 180f);
    private const float ElbowBendRadians = 15f * (MathF.PI / 180f);

    private readonly HumanoidBone[] _nodeBones;
    private readonly Quaternion _leftArmDown;
    private readonly Quaternion _rightArmDown;
    private readonly Vector3 _leftArmSwingAxis;
    private readonly Vector3 _rightArmSwingAxis;
    private readonly Quaternion _leftForeArmBend;
    private readonly Quaternion _rightForeArmBend;

    public ProceduralHumanoidAnimator(HumanoidRigAsset rig)
    {
        ReadOnlySpan<HumanoidRigNode> nodes = rig.RigNodes;
        _nodeBones = new HumanoidBone[nodes.Length];
        Array.Fill(_nodeBones, HumanoidBone.Count);

        for (int i = 0; i < rig.JointCount; i++)
        {
            HumanoidBone bone = rig.JointBones[i];
            if (bone != HumanoidBone.Count)
                _nodeBones[rig.JointNodeIndices[i]] = bone;
        }

        _leftArmDown = BuildArmDownRotation(
            rig, HumanoidBone.LeftArm, HumanoidBone.LeftForeArm,
            out Vector3 leftSwingAxis);
        _leftArmSwingAxis = leftSwingAxis;
        _rightArmDown = BuildArmDownRotation(
            rig, HumanoidBone.RightArm, HumanoidBone.RightForeArm,
            out Vector3 rightSwingAxis);
        _rightArmSwingAxis = rightSwingAxis;

        _leftForeArmBend = BuildForeArmBend(rig, HumanoidBone.LeftForeArm, HumanoidBone.LeftHand);
        _rightForeArmBend = BuildForeArmBend(rig, HumanoidBone.RightForeArm, HumanoidBone.RightHand);
    }

    public void Apply(
        int nodeIndex,
        ref Quaternion rotation,
        ref Vector3 translation,
        float stanceHeight,
        float lean,
        float modelScale,
        float pelvisDropMeters,
        float pelvisLateralOffsetMeters,
        float bodyPitch,
        float bodyRoll,
        float lookYaw,
        float lookPitch,
        float gaitPhase,
        bool reaching,
        bool preserveClipLimbs)
    {
        HumanoidBone bone = _nodeBones[nodeIndex];
        if (bone == HumanoidBone.Count)
            return;

        if (preserveClipLimbs &&
            (bone == HumanoidBone.LeftArm ||
             bone == HumanoidBone.RightArm ||
             bone == HumanoidBone.LeftForeArm ||
             bone == HumanoidBone.RightForeArm))
            return;

        float stance = Math.Clamp(stanceHeight, 0f, 1f);
        float prone = 1f - SmoothStep(0f, 0.35f, stance);
        float crouch = 1f - SmoothStep(0.35f, 1f, stance);
        float scale = MathF.Max(modelScale, 1e-4f);
        float gaitWave = MathF.Sin(gaitPhase);
        float armSwing = gaitWave * 0.26f * (1f - prone);
        float crawlSwing = gaitWave * 0.34f * prone;
        float leanRoll = lean * (12f * MathF.PI / 180f);
        Quaternion armLean = Quaternion.CreateFromAxisAngle(
            Vector3.UnitZ,
            -lean * (18f * MathF.PI / 180f) + bodyRoll * 0.12f);

        switch (bone)
        {
            case HumanoidBone.Hips:
                // Bounded drop is in metres; convert to source-rig units.
                translation.Y += Math.Clamp(
                    float.IsFinite(pelvisDropMeters) ? pelvisDropMeters : 0f,
                    -0.45f,
                    0f) / scale;
                translation.X += (lean * 0.12f +
                    Math.Clamp(
                        float.IsFinite(pelvisLateralOffsetMeters)
                            ? pelvisLateralOffsetMeters
                            : 0f,
                        -0.045f,
                        0.045f)) / scale;
                rotation = Compose(
                    rotation,
                    Quaternion.CreateFromAxisAngle(Vector3.UnitY, -lookYaw * 0.06f),
                    Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -lean * 0.05f));
                break;

            case HumanoidBone.Spine:
                rotation = Compose(
                    rotation,
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, bodyPitch * 0.22f + prone * 0.48f),
                    Quaternion.CreateFromAxisAngle(Vector3.UnitZ, leanRoll * 0.18f + bodyRoll * 0.20f));
                break;

            case HumanoidBone.Spine1:
                rotation = Compose(
                    rotation,
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, bodyPitch * 0.34f + prone * 0.64f),
                    Quaternion.CreateFromAxisAngle(Vector3.UnitZ, leanRoll * 0.46f + bodyRoll * 0.36f));
                break;

            case HumanoidBone.Spine2:
                rotation = Compose(
                    rotation,
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, bodyPitch * 0.24f + prone * 0.43f),
                    Quaternion.CreateFromAxisAngle(Vector3.UnitZ, leanRoll * 0.36f + bodyRoll * 0.28f),
                    Quaternion.CreateFromAxisAngle(Vector3.UnitY, lookYaw * 0.28f),
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, -lookPitch * 0.22f));
                break;

            case HumanoidBone.Neck:
                rotation = Compose(
                    rotation,
                    Quaternion.CreateFromAxisAngle(Vector3.UnitY, lookYaw * 0.28f),
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, -lookPitch * 0.28f - prone * 0.16f));
                break;

            case HumanoidBone.Head:
                rotation = Compose(
                    rotation,
                    Quaternion.CreateFromAxisAngle(Vector3.UnitY, lookYaw * 0.72f),
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, -lookPitch * 0.72f - prone * 0.12f + bodyPitch * 0.10f),
                    Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -lean * (18f * MathF.PI / 180f) + bodyRoll * 0.14f));
                break;

            case HumanoidBone.LeftArm:
                rotation = Compose(
                    rotation,
                    Quaternion.Slerp(Quaternion.Identity, _leftArmDown, 1f - prone),
                    Quaternion.CreateFromAxisAngle(_leftArmSwingAxis, armSwing + crawlSwing),
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, reaching ? -0.32f : prone * 0.78f),
                    armLean);
                break;

            case HumanoidBone.RightArm:
                rotation = Compose(
                    rotation,
                    Quaternion.Slerp(Quaternion.Identity, _rightArmDown, 1f - prone),
                    Quaternion.CreateFromAxisAngle(_rightArmSwingAxis, -armSwing - crawlSwing),
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, reaching ? -0.32f : prone * 0.78f),
                    armLean);
                break;

            case HumanoidBone.LeftForeArm:
                rotation = Compose(
                    rotation,
                    Quaternion.Slerp(Quaternion.Identity, _leftForeArmBend, 1f - prone * 0.6f),
                    Quaternion.CreateFromAxisAngle(
                        Vector3.UnitX,
                        reaching ? -0.75f : 0.03f + crouch * 0.12f + crawlSwing * 0.45f));
                break;

            case HumanoidBone.RightForeArm:
                rotation = Compose(
                    rotation,
                    Quaternion.Slerp(Quaternion.Identity, _rightForeArmBend, 1f - prone * 0.6f),
                    Quaternion.CreateFromAxisAngle(
                        Vector3.UnitX,
                        reaching ? -0.75f : 0.03f + crouch * 0.12f - crawlSwing * 0.45f));
                break;
        }
    }

    private static Quaternion BuildArmDownRotation(
        HumanoidRigAsset rig,
        HumanoidBone armBone,
        HumanoidBone foreArmBone,
        out Vector3 swingAxisLocal)
    {
        swingAxisLocal = Vector3.UnitX;
        if (!TryGetBindBonePose(rig, armBone, out Vector3 shoulder, out Quaternion shoulderWorldRotation) ||
            !TryGetBindBonePose(rig, foreArmBone, out Vector3 elbow, out _))
            return Quaternion.Identity;

        Vector3 restDirection = NormalizeOr(elbow - shoulder, Vector3.UnitX);
        Vector3 outward = new(restDirection.X, 0f, restDirection.Z);
        if (outward.LengthSquared() < 1e-6f)
        {
            float side = armBone == HumanoidBone.LeftArm ? -1f : 1f;
            outward = Vector3.UnitX * side;
        }
        outward = Vector3.Normalize(outward);

        Vector3 desiredDirection = Vector3.Normalize(
            outward * MathF.Cos(ArmDropRadians) -
            Vector3.UnitY * MathF.Sin(ArmDropRadians));

        Quaternion inverseShoulderRotation = Quaternion.Inverse(shoulderWorldRotation);
        Vector3 restLocal = Vector3.Transform(restDirection, inverseShoulderRotation);
        Vector3 desiredLocal = Vector3.Transform(desiredDirection, inverseShoulderRotation);

        Vector3 swingAxisWorld = Vector3.Cross(desiredDirection, Vector3.UnitZ);
        if (swingAxisWorld.LengthSquared() < 1e-6f)
            swingAxisWorld = Vector3.UnitX;
        swingAxisLocal = NormalizeOr(
            Vector3.Transform(swingAxisWorld, inverseShoulderRotation),
            Vector3.UnitX);

        return FromTo(restLocal, desiredLocal);
    }

    private static Quaternion BuildForeArmBend(
        HumanoidRigAsset rig,
        HumanoidBone foreArmBone,
        HumanoidBone handBone)
    {
        if (!TryGetBindBonePose(rig, foreArmBone, out Vector3 elbow, out Quaternion foreArmWorldRotation) ||
            !TryGetBindBonePose(rig, handBone, out Vector3 hand, out _))
            return Quaternion.Identity;

        Vector3 restDirection = NormalizeOr(hand - elbow, Vector3.UnitX);
        Vector3 bendDirection = Vector3.UnitZ -
                                restDirection * Vector3.Dot(Vector3.UnitZ, restDirection);
        if (bendDirection.LengthSquared() < 1e-6f)
            bendDirection = -Vector3.UnitY -
                            restDirection * Vector3.Dot(-Vector3.UnitY, restDirection);
        bendDirection = NormalizeOr(bendDirection, Vector3.UnitY);

        Vector3 desiredDirection = Vector3.Normalize(
            restDirection * MathF.Cos(ElbowBendRadians) +
            bendDirection * MathF.Sin(ElbowBendRadians));

        Quaternion inverseForeArmRotation = Quaternion.Inverse(foreArmWorldRotation);
        return FromTo(
            Vector3.Transform(restDirection, inverseForeArmRotation),
            Vector3.Transform(desiredDirection, inverseForeArmRotation));
    }

    private static bool TryGetBindBonePose(
        HumanoidRigAsset rig,
        HumanoidBone bone,
        out Vector3 position,
        out Quaternion worldRotation)
    {
        position = Vector3.Zero;
        worldRotation = Quaternion.Identity;
        if (!rig.TryGetBoneNodeIndex(bone, out int nodeIndex))
            return false;

        Matrix4x4 matrix = rig.GetBindPoseNodeWorldMatrix(nodeIndex);
        if (!Matrix4x4.Decompose(matrix, out _, out worldRotation, out position))
            return false;

        worldRotation = Quaternion.Normalize(worldRotation);
        return IsFinite(position) &&
               float.IsFinite(worldRotation.X) &&
               float.IsFinite(worldRotation.Y) &&
               float.IsFinite(worldRotation.Z) &&
               float.IsFinite(worldRotation.W);
    }

    private static Quaternion FromTo(Vector3 from, Vector3 to)
    {
        from = NormalizeOr(from, Vector3.UnitX);
        to = NormalizeOr(to, Vector3.UnitX);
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

        return Quaternion.Normalize(new Quaternion(Vector3.Cross(from, to), 1f + dot));
    }

    private static Vector3 NormalizeOr(Vector3 value, Vector3 fallback) =>
        value.LengthSquared() > 1e-8f && IsFinite(value)
            ? Vector3.Normalize(value)
            : Vector3.Normalize(fallback);

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) &&
        float.IsFinite(value.Y) &&
        float.IsFinite(value.Z);

    private static Quaternion Compose(Quaternion source, Quaternion a) =>
        Quaternion.Normalize(source * a);

    private static Quaternion Compose(Quaternion source, Quaternion a, Quaternion b) =>
        Quaternion.Normalize(Quaternion.Normalize(source * a) * b);

    private static Quaternion Compose(
        Quaternion source,
        Quaternion a,
        Quaternion b,
        Quaternion c) =>
        Quaternion.Normalize(Quaternion.Normalize(Quaternion.Normalize(source * a) * b) * c);

    private static Quaternion Compose(
        Quaternion source,
        Quaternion a,
        Quaternion b,
        Quaternion c,
        Quaternion d) =>
        Quaternion.Normalize(Quaternion.Normalize(
            Quaternion.Normalize(Quaternion.Normalize(source * a) * b) * c) * d);

    private static float SmoothStep(float min, float max, float value)
    {
        float t = Math.Clamp((value - min) / MathF.Max(max - min, 1e-5f), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
