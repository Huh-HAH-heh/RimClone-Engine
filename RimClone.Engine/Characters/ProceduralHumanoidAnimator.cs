using System.Numerics;

namespace RimClone.Engine.Characters;

/// <summary>
/// Adds stance, lean, look and inertial offsets to a bind-pose skeleton.
/// Locomotion leg rotations are solved later from world-locked foot targets.
/// </summary>
internal sealed class ProceduralHumanoidAnimator
{
    private readonly HumanoidBone[] _nodeBones;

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
    }

    public void Apply(
        int nodeIndex,
        ref Quaternion rotation,
        ref Vector3 translation,
        float stanceHeight,
        float lean,
        float modelScale,
        float pelvisOffsetMeters,
        float bodyPitch,
        float bodyRoll,
        float lookYaw,
        float lookPitch,
        float gaitPhase,
        bool reaching)
    {
        HumanoidBone bone = _nodeBones[nodeIndex];
        if (bone == HumanoidBone.Count)
            return;

        float stance = Math.Clamp(stanceHeight, 0f, 1f);
        float prone = 1f - SmoothStep(0f, 0.35f, stance);
        float crouch = 1f - SmoothStep(0.35f, 1f, stance);
        float scale = MathF.Max(modelScale, 1e-4f);
        float gaitWave = MathF.Sin(gaitPhase);
        float armSwing = gaitWave * 0.26f * (1f - prone);
        float crawlSwing = gaitWave * 0.34f * prone;
        float leanRoll = lean * (12f * MathF.PI / 180f);

        switch (bone)
        {
            case HumanoidBone.Hips:
                translation.Y += pelvisOffsetMeters / scale;
                translation.X += lean * 0.12f / scale;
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
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, reaching ? -0.32f : armSwing + crawlSwing + prone * 0.78f),
                    Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -lean * (18f * MathF.PI / 180f) + bodyRoll * 0.12f));
                break;

            case HumanoidBone.RightArm:
                rotation = Compose(
                    rotation,
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, reaching ? -0.32f : -armSwing - crawlSwing + prone * 0.78f),
                    Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -lean * (18f * MathF.PI / 180f) + bodyRoll * 0.12f));
                break;

            case HumanoidBone.LeftForeArm:
                rotation = Compose(
                    rotation,
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, reaching ? -0.75f : 0.10f + crouch * 0.12f + crawlSwing * 0.45f));
                break;

            case HumanoidBone.RightForeArm:
                rotation = Compose(
                    rotation,
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, reaching ? -0.75f : 0.10f + crouch * 0.12f - crawlSwing * 0.45f));
                break;
        }
    }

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
