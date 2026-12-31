using System.Numerics;

namespace RimClone.Engine.Characters;

internal enum HumanoidHandSide : byte
{
    Left,
    Right
}

internal enum HumanoidHeldItem : byte
{
    None,
    Welder,
    Rifle
}

/// <summary>
/// Two independent hand slots plus a selected hand, matching the SS3D
/// inventory/presentation split. Item ownership stays on the unit; the pose
/// evaluator consumes this compact state and solves the wrists in model space.
/// </summary>
internal sealed class HumanoidHands
{
    public HumanoidHandSide ActiveHand { get; private set; } = HumanoidHandSide.Right;
    public HumanoidHeldItem LeftItem { get; private set; }
    public HumanoidHeldItem RightItem { get; private set; }

    public HumanoidHeldItem ActiveItem =>
        ActiveHand == HumanoidHandSide.Left ? LeftItem : RightItem;

    public HumanoidHandSide SupportHand =>
        ActiveHand == HumanoidHandSide.Left ? HumanoidHandSide.Right : HumanoidHandSide.Left;

    public bool HasTwoHandGrip => ActiveItem == HumanoidHeldItem.Rifle;

    public bool SetActiveHand(HumanoidHandSide side)
    {
        if (ActiveHand == side)
            return false;
        ActiveHand = side;
        return true;
    }

    public void ToggleActiveHand() =>
        ActiveHand = ActiveHand == HumanoidHandSide.Left
            ? HumanoidHandSide.Right
            : HumanoidHandSide.Left;

    public void SetActiveItem(HumanoidHeldItem item)
    {
        if (ActiveHand == HumanoidHandSide.Left)
        {
            LeftItem = item;
            if (item == HumanoidHeldItem.Rifle)
                RightItem = HumanoidHeldItem.None;
        }
        else
        {
            RightItem = item;
            if (item == HumanoidHeldItem.Rifle)
                LeftItem = HumanoidHeldItem.None;
        }
    }

    public void Clear() => LeftItem = RightItem = HumanoidHeldItem.None;

    public static HumanoidBone ActiveHandBone(HumanoidHandSide side) =>
        side == HumanoidHandSide.Left ? HumanoidBone.LeftHand : HumanoidBone.RightHand;

    public static HumanoidBone ActiveArmBone(HumanoidHandSide side) =>
        side == HumanoidHandSide.Left ? HumanoidBone.LeftArm : HumanoidBone.RightArm;

    public static HumanoidBone ActiveForeArmBone(HumanoidHandSide side) =>
        side == HumanoidHandSide.Left ? HumanoidBone.LeftForeArm : HumanoidBone.RightForeArm;
}
