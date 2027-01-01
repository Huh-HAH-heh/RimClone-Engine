namespace RimClone.Engine.Characters;

internal static class HumanoidRagdollDefinition
{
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

    public const float CapsuleRadiusScale = 0.90f;

    public static readonly float[] CapsuleRadii =
    [
        0.16f, 0.12f, 0.115f,
        0.075f, 0.062f, 0.075f, 0.062f,
        0.092f, 0.075f, 0.092f, 0.075f
    ];

    public static readonly float[] CapsuleHalfHeights =
    [
        0.13f, 0.14f, 0.105f,
        0.14f, 0.13f, 0.14f, 0.13f,
        0.19f, 0.18f, 0.19f, 0.18f
    ];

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
