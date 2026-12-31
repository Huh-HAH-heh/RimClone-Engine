using System.Numerics;
using Brutal.JoltApi;
using Brutal.Numerics;

namespace RimClone.Engine.Terrain;

internal sealed partial class TerrainPhysicsWorld
{
    private const int HumanoidCapsuleLevels = 64;
    private const float HumanoidCapsuleRadius = 0.20f;
    private const float HumanoidCapsuleMinHeight = 0.55f;
    private const float HumanoidCapsuleMaxHeight = 1.80f;

    private Shape[] _humanoidCapsuleShapes = [];
    private float[] _humanoidCapsuleHeights = [];

    internal static float GetHumanoidCapsuleHeight(float stanceHeight)
    {
        float stance = Math.Clamp(float.IsFinite(stanceHeight) ? stanceHeight : 1f, 0f, 1f);
        if (stance <= 0.35f)
        {
            float t = stance / 0.35f;
            t = t * t * (3f - 2f * t);
            return HumanoidCapsuleMinHeight + (1.05f - HumanoidCapsuleMinHeight) * t;
        }

        float standing = (stance - 0.35f) / 0.65f;
        standing = standing * standing * (3f - 2f * standing);
        return 1.05f + (HumanoidCapsuleMaxHeight - 1.05f) * standing;
    }

    internal CharacterVirtual CreateHumanoidCharacter(Vector3 position)
    {
        EnsureHumanoidCapsules();

        using var settings = CharacterVirtualSettings.Create();
        settings.SetShape(_humanoidCapsuleShapes[^1]);
        settings.SetUp(new float3(0f, 1f, 0f));
        settings.SetMaxSlopeAngle(MathF.PI * 0.25f);
        settings.SetPredictiveContactDistance(0.08f);
        settings.SetCharacterPadding(0.02f);
        settings.SetPenetrationRecoverySpeed(1f);
        settings.SetMaxStrength(100f);

        CharacterVirtual character = CharacterVirtual.Create(
            settings,
            new float3(position.X, position.Y, position.Z),
            floatQuat.Identity,
            _physicsSystem);
        if (character.IsNull())
            throw new InvalidOperationException("Jolt could not create humanoid CharacterVirtual.");
        return character;
    }

    internal bool SetHumanoidCharacterHeight(
        ref CharacterVirtual character,
        float previousHeight,
        float requestedHeight,
        out float appliedHeight)
    {
        EnsureHumanoidCapsules();

        float height = Math.Clamp(
            requestedHeight,
            HumanoidCapsuleMinHeight,
            HumanoidCapsuleMaxHeight);
        int index = (int)MathF.Round(
            (height - HumanoidCapsuleMinHeight) /
            (HumanoidCapsuleMaxHeight - HumanoidCapsuleMinHeight) *
            (HumanoidCapsuleLevels - 1));
        index = Math.Clamp(index, 0, HumanoidCapsuleLevels - 1);
        appliedHeight = _humanoidCapsuleHeights[index];

        if (MathF.Abs(appliedHeight - previousHeight) < 1e-4f)
            return true;

        Shape shape = _humanoidCapsuleShapes[index];
        if (!character.SetShape(
                shape,
                0.12f,
                default,
                default,
                default,
                default,
                _tempAllocator))
        {
            appliedHeight = previousHeight;
            return false;
        }

        character.SetInnerBodyShape(shape);

        // CharacterVirtual position is the capsule center. Move it by half the
        // height delta to keep the lower cap on the same terrain contact plane.
        float3 position = character.GetPosition();
        position.Y += (appliedHeight - previousHeight) * 0.5f;
        character.SetPosition(position);
        return true;
    }

    private void EnsureHumanoidCapsules()
    {
        if (_humanoidCapsuleShapes.Length != 0)
            return;

        var shapes = new Shape[HumanoidCapsuleLevels];
        var heights = new float[HumanoidCapsuleLevels];
        try
        {
            for (int i = 0; i < HumanoidCapsuleLevels; i++)
            {
                float height = HumanoidCapsuleMinHeight +
                    (HumanoidCapsuleMaxHeight - HumanoidCapsuleMinHeight) *
                    i / (HumanoidCapsuleLevels - 1f);
                float cylinderHalfHeight = Math.Max(
                    0.001f,
                    (height - 2f * HumanoidCapsuleRadius) * 0.5f);

                using var settings = CapsuleShapeSettings.Create(
                    cylinderHalfHeight,
                    HumanoidCapsuleRadius,
                    default);
                shapes[i] = settings.CreateShape();
                if (shapes[i].IsNull())
                    throw new InvalidOperationException(
                        $"Jolt failed to create humanoid capsule level {i}.");
                heights[i] = height;
            }
        }
        catch
        {
            for (int i = 0; i < shapes.Length; i++)
                if (!shapes[i].IsNull())
                    shapes[i].Dispose();
            throw;
        }

        _humanoidCapsuleShapes = shapes;
        _humanoidCapsuleHeights = heights;
    }

    private void DisposeHumanoidCapsules()
    {
        for (int i = _humanoidCapsuleShapes.Length - 1; i >= 0; i--)
            if (!_humanoidCapsuleShapes[i].IsNull())
                _humanoidCapsuleShapes[i].Dispose();

        _humanoidCapsuleShapes = [];
        _humanoidCapsuleHeights = [];
    }
}
