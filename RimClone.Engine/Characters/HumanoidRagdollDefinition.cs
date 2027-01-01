using System.Numerics;

namespace RimClone.Engine.Characters;

internal enum HumanoidJointConstraintKind : byte
{
    None,
    SwingTwist,
    Hinge
}

internal readonly record struct HumanoidJointProfile(
    HumanoidJointConstraintKind Kind,
    float NormalHalfConeRadians,
    float PlaneHalfConeRadians,
    float TwistLimitRadians,
    float HingeMaxAngleRadians,
    Vector3 BendDirection);

internal static class HumanoidRagdollDefinition
{
    private const float DegreesToRadians = MathF.PI / 180f;

    // Compact physical skeleton: pelvis, chest, head, both upper/lower arms,
    // and both upper/lower legs. Parents precede children as required by Jolt.
    public static readonly HumanoidBone[] Bones =
    [
        HumanoidBone.Hips,
        HumanoidBone.Spine2,
        HumanoidBone.Head,
        HumanoidBone.LeftArm,
        HumanoidBone.LeftForeArm,
        HumanoidBone.RightArm,
        HumanoidBone.RightForeArm,
        HumanoidBone.LeftUpLeg,
        HumanoidBone.LeftLeg,
        HumanoidBone.RightUpLeg,
        HumanoidBone.RightLeg
    ];

    public static readonly int[] ParentIndices =
    [
        -1, 0, 1, 1, 3, 1, 5, 0, 7, 0, 9
    ];

    // LinearCast and the larger forearm/shin capsules need the full nominal radius.
    public const float CapsuleRadiusScale = 1.0f;

    public static readonly float[] CapsuleRadii =
    [
        0.16f, 0.12f, 0.115f,
        0.075f, 0.062f, 0.075f, 0.062f,
        0.092f, 0.075f, 0.092f, 0.075f
    ];

    // Half-height is the cylindrical half-height. +0.08 m on each side
    // increases total capsule length by +0.16 m for forearms and lower legs.
    public static readonly float[] CapsuleHalfHeights =
    [
        0.13f, 0.14f, 0.105f,
        0.14f, 0.21f, 0.14f, 0.21f,
        0.19f, 0.26f, 0.19f, 0.26f
    ];

    public static HumanoidJointProfile GetProfile(HumanoidBone bone) => bone switch
    {
        // A hinge has a genuinely one-sided range: flex only, no reverse fold.
        // The hinge's single permitted DOF also locks axial twist to zero (inside ±10°).
        HumanoidBone.LeftForeArm or HumanoidBone.RightForeArm =>
            new(
                HumanoidJointConstraintKind.Hinge,
                0f, 0f, 0f,
                135f * DegreesToRadians,
                Vector3.UnitZ),

        HumanoidBone.LeftLeg or HumanoidBone.RightLeg =>
            new(
                HumanoidJointConstraintKind.Hinge,
                0f, 0f, 0f,
                130f * DegreesToRadians,
                -Vector3.UnitZ),

        // Shoulders and hips: broad but anatomical swing, limited axial twist.
        HumanoidBone.LeftArm or HumanoidBone.RightArm or
        HumanoidBone.LeftUpLeg or HumanoidBone.RightUpLeg =>
            new(
                HumanoidJointConstraintKind.SwingTwist,
                105f * DegreesToRadians,
                95f * DegreesToRadians,
                40f * DegreesToRadians,
                0f,
                Vector3.UnitZ),

        // Chest and neck/head: softer, smaller movement envelope.
        HumanoidBone.Spine2 or HumanoidBone.Head =>
            new(
                HumanoidJointConstraintKind.SwingTwist,
                25f * DegreesToRadians,
                20f * DegreesToRadians,
                20f * DegreesToRadians,
                0f,
                Vector3.UnitZ),

        _ => default
    };

    public static int GetJointForPart(HumanoidBodyPart part) => part switch
    {
        HumanoidBodyPart.Torso => 1,
        HumanoidBodyPart.Head => 2,
        HumanoidBodyPart.LeftArm => 3,
        HumanoidBodyPart.RightArm => 5,
        HumanoidBodyPart.LeftHand => 4,
        HumanoidBodyPart.RightHand => 6,
        HumanoidBodyPart.LeftLeg => 7,
        HumanoidBodyPart.RightLeg => 9,
        _ => -1
    };
}
