using System.Numerics;

namespace RimClone.Engine.Characters;

[Flags]
internal enum ClothLayerMask : uint
{
    None = 0,
    Underwear = 1u << 0,
    Jumpsuit = 1u << 1,
    ArmorVest = 1u << 2,
    HeadgearMask = 1u << 3,
    GlovesBoots = 1u << 4,
    BackpackBelt = 1u << 5,
    All = (1u << 6) - 1u
}

internal enum WardrobePreset : byte
{
    None,
    Civilian,
    Worker,
    Security,
    EvaSuit
}

internal readonly record struct WardrobeLoadout(
    WardrobePreset Preset,
    ClothLayerMask VisibleLayersMask,
    ClothLayerMask HiddenLowerLayersMask,
    VisibleBodyPartsMask CoveredBodyPartsMask,
    float ArmorRating,
    bool IsAirtight,
    Vector4 Tint);

internal readonly record struct ClothLayerDefinition(
    ClothLayerMask Layer,
    ClothLayerMask HidesLowerLayers,
    float ArmorRating,
    bool RequiresHelmetForSeal,
    VisibleBodyPartsMask CoveredParts,
    float ShellOffsetMeters);

internal readonly record struct WardrobeGeometry(
    HumanoidSkinVertex[] Vertices,
    uint[] Indices,
    int BodyIndexCount,
    int FirstIndex,
    int IndexCount);

internal static class WardrobeSystem
{
    public const float JumpsuitOffsetMeters = 0.012f;
    public const float ArmorVestOffsetMeters = 0.025f;
    public const float HelmetOffsetMeters = 0.022f;
    public const float BootsBackpackOffsetMeters = 0.020f;
    public const float MaximumShellOffsetMeters = ArmorVestOffsetMeters;

    // The shell mesh is uploaded once; these profiles only change per-instance
    // visibility, coverage and PBR tint. No animation or gear change re-uploads it.
    private static readonly ClothLayerDefinition[] LayerDefinitions =
    [
        new(ClothLayerMask.Underwear, ClothLayerMask.None, 0f, false,
            VisibleBodyPartsMask.Torso | VisibleBodyPartsMask.LeftArm |
            VisibleBodyPartsMask.RightArm | VisibleBodyPartsMask.LeftLeg |
            VisibleBodyPartsMask.RightLeg, 0f),
        new(ClothLayerMask.Jumpsuit, ClothLayerMask.Underwear, 1f, false,
            VisibleBodyPartsMask.Torso | VisibleBodyPartsMask.LeftArm |
            VisibleBodyPartsMask.RightArm | VisibleBodyPartsMask.LeftLeg |
            VisibleBodyPartsMask.RightLeg, JumpsuitOffsetMeters),
        new(ClothLayerMask.ArmorVest, ClothLayerMask.Jumpsuit, 18f, false,
            VisibleBodyPartsMask.Torso, ArmorVestOffsetMeters),
        new(ClothLayerMask.HeadgearMask, ClothLayerMask.None, 8f, true,
            VisibleBodyPartsMask.Head, HelmetOffsetMeters),
        new(ClothLayerMask.GlovesBoots, ClothLayerMask.None, 3f, false,
            VisibleBodyPartsMask.LeftHand | VisibleBodyPartsMask.RightHand |
            VisibleBodyPartsMask.LeftLeg | VisibleBodyPartsMask.RightLeg, BootsBackpackOffsetMeters),
        new(ClothLayerMask.BackpackBelt, ClothLayerMask.None, 1f, false,
            VisibleBodyPartsMask.Torso, BootsBackpackOffsetMeters)
    ];

    public static WardrobeLoadout GetLoadout(WardrobePreset preset)
    {
        ClothLayerMask layers = preset switch
        {
            WardrobePreset.None => ClothLayerMask.None,
            WardrobePreset.Civilian =>
                ClothLayerMask.Underwear | ClothLayerMask.Jumpsuit |
                ClothLayerMask.GlovesBoots | ClothLayerMask.BackpackBelt,
            WardrobePreset.Worker =>
                ClothLayerMask.Underwear | ClothLayerMask.Jumpsuit |
                ClothLayerMask.HeadgearMask | ClothLayerMask.GlovesBoots |
                ClothLayerMask.BackpackBelt,
            WardrobePreset.Security => ClothLayerMask.All,
            WardrobePreset.EvaSuit => ClothLayerMask.All,
            _ => ClothLayerMask.None
        };

        float armor = 0f;
        ClothLayerMask hiddenLower = ClothLayerMask.None;
        VisibleBodyPartsMask coveredBodyParts = VisibleBodyPartsMask.None;
        for (int i = 0; i < LayerDefinitions.Length; i++)
        {
            ClothLayerDefinition layer = LayerDefinitions[i];
            if ((layers & layer.Layer) == 0)
                continue;
            armor += layer.ArmorRating;
            hiddenLower |= layer.HidesLowerLayers;
            coveredBodyParts |= layer.CoveredParts;
        }

        bool airtight = preset == WardrobePreset.EvaSuit &&
                        (layers & (ClothLayerMask.ArmorVest | ClothLayerMask.HeadgearMask)) ==
                        (ClothLayerMask.ArmorVest | ClothLayerMask.HeadgearMask);
        Vector4 tint = preset switch
        {
            WardrobePreset.Civilian => new Vector4(0.86f, 0.88f, 0.91f, 1f),
            WardrobePreset.Worker => new Vector4(0.88f, 0.76f, 0.40f, 1f),
            WardrobePreset.Security => Vector4.One,
            WardrobePreset.EvaSuit => new Vector4(0.80f, 0.91f, 0.96f, 1f),
            _ => Vector4.One
        };
        return new WardrobeLoadout(
            preset,
            layers,
            hiddenLower,
            coveredBodyParts,
            armor,
            airtight,
            tint);
    }

    public static WardrobeGeometry AppendShell(
        HumanoidSkinVertex[] bodyVertices,
        uint[] bodyIndices,
        HumanoidAnatomicalZone[] triangleZones,
        float sourceHeight)
    {
        if (bodyIndices.Length == 0 ||
            bodyIndices.Length % 3 != 0 ||
            triangleZones.Length != bodyIndices.Length / 3)
            throw new ArgumentException("Humanoid source geometry is not a valid triangle list.");

        var vertices = new HumanoidSkinVertex[
            checked(bodyVertices.Length + bodyIndices.Length)];
        bodyVertices.CopyTo(vertices, 0);

        var indices = new uint[checked(bodyIndices.Length * 2)];
        bodyIndices.CopyTo(indices, 0);

        if (!float.IsFinite(sourceHeight) ||
            MathF.Abs(sourceHeight - HumanoidRigAsset.StandardizedHeightMeters) > 0.001f)
            throw new InvalidDataException(
                $"Wardrobe shell requires a metric 1.80m rig; received {sourceHeight:0.###}m.");

        int shellVertexBase = bodyVertices.Length;
        int shellIndexBase = bodyIndices.Length;

        for (int triangle = 0; triangle < triangleZones.Length; triangle++)
        {
            int source = triangle * 3;
            HumanoidSkinVertex a = bodyVertices[checked((int)bodyIndices[source])];
            HumanoidSkinVertex b = bodyVertices[checked((int)bodyIndices[source + 1])];
            HumanoidSkinVertex c = bodyVertices[checked((int)bodyIndices[source + 2])];

            Vector3 faceNormal = Vector3.Cross(
                b.Position - a.Position,
                c.Position - a.Position);
            faceNormal = faceNormal.LengthSquared() > 1e-12f
                ? Vector3.Normalize(faceNormal)
                : Vector3.UnitY;

            Vector3 triangleNormal = a.Normal + b.Normal + c.Normal;
            triangleNormal = triangleNormal.LengthSquared() > 1e-12f
                ? Vector3.Normalize(triangleNormal)
                : faceNormal;
            Vector3 triangleCenter = (a.Position + b.Position + c.Position) / 3f;
            bool visorTriangle =
                triangleZones[triangle] == HumanoidAnatomicalZone.Head &&
                triangleNormal.Z > 0.60f &&
                MathF.Abs(triangleNormal.X) < 0.58f &&
                triangleCenter.Y > sourceHeight * 0.80f &&
                triangleCenter.Y < sourceHeight * 0.97f;

            float shellOffset = GetShellOffset(triangleZones[triangle]);
            Vector4 color = ZoneColor(triangleZones[triangle]);
            Vector4 material = ZoneMaterial(triangleZones[triangle]);

            for (int corner = 0; corner < 3; corner++)
            {
                HumanoidSkinVertex vertex = corner switch
                {
                    0 => a,
                    1 => b,
                    _ => c
                };

                Vector3 normal = vertex.Normal.LengthSquared() > 1e-12f
                    ? Vector3.Normalize(vertex.Normal)
                    : faceNormal;

                // Preserve the original JOINTS_0 / WEIGHTS_0 exactly.
                Vector4 sourceMaterial = vertex.Material;
                vertex.Position += normal * shellOffset;
                vertex.Normal = normal;
                vertex.BaseColor = color;
                vertex.Material = material;

                // Preserve the source GLB's Beta_Joints mask when clothing is
                // enabled: those hinge triangles stay dark brushed steel rather
                // than being painted over as fabric sleeves or trousers.
                if (sourceMaterial.Y >= 0.60f)
                {
                    vertex.BaseColor = new Vector4(0.10f, 0.12f, 0.14f, 1f);
                    vertex.Material.Y = 0.85f;
                    vertex.Material.Z = 0.35f;
                }

                // The second index range is the outer garment shell; its
                // body-part id remains identical to the underlying body triangle.
                vertex.GeometryLayer = 1f;
                // All three triangle corners carry the same flat mask.
                vertex.Material.W = visorTriangle ? 0.78f : 0f;

                int outputVertex = shellVertexBase + source + corner;
                vertices[outputVertex] = vertex;
                indices[shellIndexBase + source + corner] = checked((uint)outputVertex);
            }
        }

        return new WardrobeGeometry(
            vertices,
            indices,
            bodyIndices.Length,
            bodyIndices.Length,
            bodyIndices.Length);
    }

    private static float GetLayerOffset(ClothLayerMask layer)
    {
        for (int i = 0; i < LayerDefinitions.Length; i++)
            if (LayerDefinitions[i].Layer == layer)
                return LayerDefinitions[i].ShellOffsetMeters;
        return 0f;
    }

    // The renderer shares one immutable torso shell between vest and backpack.
    // Where layers overlap, use their maximum clearance so the shell cannot
    // collapse into another layer or require a per-preset GPU mesh upload.
    private static float GetShellOffset(HumanoidAnatomicalZone zone) => zone switch
    {
        HumanoidAnatomicalZone.Head => GetLayerOffset(ClothLayerMask.HeadgearMask),
        HumanoidAnatomicalZone.Torso => MathF.Max(
            GetLayerOffset(ClothLayerMask.ArmorVest),
            GetLayerOffset(ClothLayerMask.BackpackBelt)),
        HumanoidAnatomicalZone.Hands or HumanoidAnatomicalZone.Feet =>
            GetLayerOffset(ClothLayerMask.GlovesBoots),
        HumanoidAnatomicalZone.Arms or HumanoidAnatomicalZone.Legs =>
            GetLayerOffset(ClothLayerMask.Jumpsuit),
        _ => GetLayerOffset(ClothLayerMask.Jumpsuit)
    };

    private static Vector4 ZoneColor(HumanoidAnatomicalZone zone) => zone switch
    {
        HumanoidAnatomicalZone.Head => new Vector4(0.16f, 0.19f, 0.22f, 1f), // gunmetal helmet
        HumanoidAnatomicalZone.Torso => new Vector4(0.075f, 0.085f, 0.095f, 1f), // graphite carrier
        HumanoidAnatomicalZone.Arms => new Vector4(0.10f, 0.12f, 0.09f, 1f), // dark olive fabric
        HumanoidAnatomicalZone.Hands => new Vector4(0.035f, 0.042f, 0.040f, 1f),
        HumanoidAnatomicalZone.Legs => new Vector4(0.075f, 0.095f, 0.060f, 1f), // olive trousers
        HumanoidAnatomicalZone.Feet => new Vector4(0.018f, 0.021f, 0.024f, 1f), // black boots
        _ => new Vector4(0.10f, 0.12f, 0.09f, 1f)
    };

    // x: texture layer, y: metallic, z: roughness, w: emissive visor mask.
    private static Vector4 ZoneMaterial(HumanoidAnatomicalZone zone) => zone switch
    {
        HumanoidAnatomicalZone.Head => new Vector4(0f, 0.85f, 0.35f, 0f),
        HumanoidAnatomicalZone.Torso => new Vector4(0f, 0.16f, 0.88f, 0f),
        HumanoidAnatomicalZone.Arms => new Vector4(0f, 0.08f, 0.88f, 0f),
        HumanoidAnatomicalZone.Hands => new Vector4(0f, 0.12f, 0.86f, 0f),
        HumanoidAnatomicalZone.Legs => new Vector4(0f, 0.04f, 0.89f, 0f),
        HumanoidAnatomicalZone.Feet => new Vector4(0f, 0.22f, 0.72f, 0f),
        _ => new Vector4(0f, 0.08f, 0.84f, 0f)
    };
}
