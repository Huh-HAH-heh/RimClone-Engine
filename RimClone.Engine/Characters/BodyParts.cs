using System.Numerics;

namespace RimClone.Engine.Characters;

internal enum HumanoidBodyPart : byte
{
    Head,
    Torso,
    LeftArm,
    RightArm,
    LeftHand,
    RightHand,
    LeftLeg,
    RightLeg,
    Count
}

[Flags]
internal enum VisibleBodyPartsMask : uint
{
    None = 0,
    Head = 1u << (int)HumanoidBodyPart.Head,
    Torso = 1u << (int)HumanoidBodyPart.Torso,
    LeftArm = 1u << (int)HumanoidBodyPart.LeftArm,
    RightArm = 1u << (int)HumanoidBodyPart.RightArm,
    LeftHand = 1u << (int)HumanoidBodyPart.LeftHand,
    RightHand = 1u << (int)HumanoidBodyPart.RightHand,
    LeftLeg = 1u << (int)HumanoidBodyPart.LeftLeg,
    RightLeg = 1u << (int)HumanoidBodyPart.RightLeg,
    All = (1u << (int)HumanoidBodyPart.Count) - 1u
}

internal enum HumanoidBodyPartStatus : byte
{
    Attached,
    Severed,
    Prosthetic
}

internal enum HumanoidDamageType : byte
{
    Bruise,
    Cut,
    Burn
}

internal struct HumanoidBodyPartState
{
    public float Hp;
    public float MaxHp;
    public HumanoidDamageType DamageType;
    public HumanoidBodyPartStatus Status;

    public readonly bool IsAttached => Status != HumanoidBodyPartStatus.Severed;
    public readonly bool IsUsable => Status == HumanoidBodyPartStatus.Attached && Hp > 0f;
}

internal readonly record struct HumanoidBodyPartRange(int FirstIndex, int IndexCount);

internal static class HumanoidBodyParts
{
    public const float DefaultPartHp = 100f;

    public static void Initialize(Span<HumanoidBodyPartState> parts)
    {
        if (parts.Length < (int)HumanoidBodyPart.Count)
            throw new ArgumentException("Body part span is too small.", nameof(parts));

        for (int i = 0; i < (int)HumanoidBodyPart.Count; i++)
        {
            parts[i] = new HumanoidBodyPartState
            {
                Hp = DefaultPartHp,
                MaxHp = DefaultPartHp,
                DamageType = HumanoidDamageType.Bruise,
                Status = HumanoidBodyPartStatus.Attached
            };
        }
    }

    public static VisibleBodyPartsMask BuildVisibleMask(ReadOnlySpan<HumanoidBodyPartState> parts)
    {
        uint mask = 0;
        int count = Math.Min(parts.Length, (int)HumanoidBodyPart.Count);
        for (int i = 0; i < count; i++)
            if (parts[i].IsAttached)
                mask |= 1u << i;
        return (VisibleBodyPartsMask)mask;
    }
}
