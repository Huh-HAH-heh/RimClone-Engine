using System.Numerics;

namespace RimClone.Engine.Characters;

/// <summary>
/// Continuous stance, foot IK and lean offsets layered over sampled glTF pose.
/// </summary>
internal sealed class ProceduralHumanoidAnimator
{
    private readonly HumanoidBone[] _nodeBones;

    public ProceduralHumanoidAnimator(HumanoidRigAsset rig)
    {
        _nodeBones = new HumanoidBone[rig.RigNodes.Length];
        Array.Fill(_nodeBones, HumanoidBone.Count);

        ReadOnlySpan<HumanoidBone> bones = rig.JointBones;
        ReadOnlySpan<int> nodeIndices = rig.JointNodeIndices;
        for (int i = 0; i < bones.Length; i++)
            _nodeBones[nodeIndices[i]] = bones[i];
    }

    public void Apply(
        int nodeIndex,
        ref Quaternion rotation,
        ref Vector3 translation,
        float stanceHeight,
        float lean,
        float modelScale,
        float leftFootHeightDelta,
        float rightFootHeightDelta)
    {
        HumanoidBone bone = _nodeBones[nodeIndex];
        if (bone == HumanoidBone.Count)
            return;

        float stance = Math.Clamp(float.IsFinite(stanceHeight) ? stanceHeight : 1f, 0f, 1f);
        float sideLean = Math.Clamp(float.IsFinite(lean) ? lean : 0f, -1f, 1f);
        float localScale = Math.Max(float.IsFinite(modelScale) ? modelScale : 1f, 1e-4f);

        float crouch = 1f - SmoothStep(0.35f, 1f, stance);
        float prone = 1f - SmoothStep(0f, 0.35f, stance);
        float radians = MathF.PI / 180f;

        float pelvisLowering = 0.25f * crouch + 0.66f * prone;
        float pelvisHeight = Math.Max(0.20f, 0.88f - pelvisLowering);
        float forwardReach = 0.06f * crouch + 0.34f * prone;

        SolveTwoBone(
            0.45f, 0.45f,
            Math.Max(0.06f, pelvisHeight - leftFootHeightDelta),
            forwardReach,
            out float leftHip,
            out float leftKnee);
        SolveTwoBone(
            0.45f, 0.45f,
            Math.Max(0.06f, pelvisHeight - rightFootHeightDelta),
            forwardReach,
            out float rightHip,
            out float rightKnee);

        // The solver is additive to the imported animation. Subtract the
        // straight standing solution so stance=1 on flat ground is neutral.
        SolveTwoBone(0.45f, 0.45f, 0.88f, 0f,
            out float standingHip, out float standingKnee);
        leftHip -= standingHip;
        rightHip -= standingHip;
        leftKnee -= standingKnee;
        rightKnee -= standingKnee;

        switch (bone)
        {
            case HumanoidBone.Hips:
                translation.Y -= pelvisLowering / localScale;
                translation.X += sideLean * 0.12f / localScale;
                break;

            case HumanoidBone.Spine:
                rotation = Compose(
                    rotation,
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, prone * 0.40f));
                break;

            case HumanoidBone.Spine1:
                rotation = Compose(
                    rotation,
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, prone * 0.72f) *
                    Quaternion.CreateFromAxisAngle(Vector3.UnitZ, sideLean * 12f * radians));
                break;

            case HumanoidBone.Spine2:
                rotation = Compose(
                    rotation,
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, prone * 0.36f) *
                    Quaternion.CreateFromAxisAngle(Vector3.UnitZ, sideLean * 12f * radians));
                break;

            case HumanoidBone.Neck:
                rotation = Compose(
                    rotation,
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, -prone * 0.25f) *
                    Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -sideLean * 0.12f));
                break;

            case HumanoidBone.Head:
                rotation = Compose(
                    rotation,
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, -prone * 0.38f) *
                    Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -sideLean * 18f * radians));
                break;

            case HumanoidBone.LeftUpLeg:
                rotation = Compose(
                    rotation,
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, leftHip));
                break;

            case HumanoidBone.RightUpLeg:
                rotation = Compose(
                    rotation,
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, rightHip));
                break;

            case HumanoidBone.LeftLeg:
                rotation = Compose(
                    rotation,
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, leftKnee));
                break;

            case HumanoidBone.RightLeg:
                rotation = Compose(
                    rotation,
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, rightKnee));
                break;

            case HumanoidBone.LeftFoot:
                rotation = Compose(
                    rotation,
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, -leftHip - leftKnee * 0.72f));
                break;

            case HumanoidBone.RightFoot:
                rotation = Compose(
                    rotation,
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, -rightHip - rightKnee * 0.72f));
                break;

            case HumanoidBone.LeftArm:
            case HumanoidBone.RightArm:
                rotation = Compose(
                    rotation,
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, prone * 0.24f));
                break;
        }
    }

    private static void SolveTwoBone(
        float upperLength,
        float lowerLength,
        float verticalReach,
        float forwardReach,
        out float hipAngle,
        out float kneeAngle)
    {
        float distance = MathF.Sqrt(
            verticalReach * verticalReach + forwardReach * forwardReach);
        distance = Math.Clamp(
            distance,
            MathF.Abs(upperLength - lowerLength) + 1e-3f,
            upperLength + lowerLength - 1e-3f);

        float kneeCosine = Math.Clamp(
            (upperLength * upperLength + lowerLength * lowerLength - distance * distance) /
            (2f * upperLength * lowerLength),
            -1f,
            1f);
        kneeAngle = MathF.PI - MathF.Acos(kneeCosine);

        float hipCosine = Math.Clamp(
            (upperLength * upperLength + distance * distance - lowerLength * lowerLength) /
            (2f * upperLength * distance),
            -1f,
            1f);
        hipAngle = MathF.Atan2(forwardReach, verticalReach) - MathF.Acos(hipCosine);
    }

    private static float SmoothStep(float start, float end, float value)
    {
        float t = Math.Clamp((value - start) / Math.Max(end - start, 1e-5f), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static Quaternion Compose(Quaternion current, Quaternion offset) =>
        Quaternion.Normalize(current * offset);
}
