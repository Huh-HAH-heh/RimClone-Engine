using System.Numerics;
using System.Runtime.InteropServices;
using Arch.Core;

namespace RimClone.Engine.Simulation;

[StructLayout(LayoutKind.Sequential)]
internal struct WorldTransform
{
    public Vector3 Position;
    public Quaternion Rotation;
    public Vector3 Scale;

    public WorldTransform(Vector3 position, Quaternion rotation, Vector3 scale)
    {
        Position = position;
        Rotation = rotation;
        Scale = scale;
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct PhysicsBodyLink
{
    public uint BodyId;
    public bool IsDynamic;

    public PhysicsBodyLink(uint bodyId, bool isDynamic)
    {
        BodyId = bodyId;
        IsDynamic = isDynamic;
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct StructuralGraphRef
{
    public int GraphHandle;

    public StructuralGraphRef(int graphHandle) => GraphHandle = graphHandle;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RenderModuleInstance
{
    public const uint Destroyed = 1u << 0;
    public const uint Damaged = 1u << 1;

    public Entity Owner;
    public int NodeIndex;
    public int MeshType;
    public Vector4 BaseColor;
    public uint Flags;

    public RenderModuleInstance(
        Entity owner,
        int nodeIndex,
        int meshType,
        Vector4 baseColor,
        uint flags = 0)
    {
        Owner = owner;
        NodeIndex = nodeIndex;
        MeshType = meshType;
        BaseColor = baseColor;
        Flags = flags;
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct EntityRenderData
{
    public Vector3 Position;
    public Quaternion Rotation;
    public Vector3 Scale;
    public Vector4 BaseColor;
    public int MeshType;
    public uint Flags;
    public uint OwnerId;
    public uint NodeIndex;

    public EntityRenderData(
        Vector3 position,
        Quaternion rotation,
        Vector3 scale,
        Vector4 baseColor,
        int meshType,
        uint flags,
        uint ownerId,
        uint nodeIndex)
    {
        Position = position;
        Rotation = rotation;
        Scale = scale;
        BaseColor = baseColor;
        MeshType = meshType;
        Flags = flags;
        OwnerId = ownerId;
        NodeIndex = nodeIndex;
    }
}


/// <summary>
/// CPU-side PBR material extracted from a glTF material. Texture data stays
/// compressed until the single immutable GPU material-array upload.
/// </summary>
internal sealed record EntityPbrMaterial(
    float MetallicFactor,
    float RoughnessFactor,
    float NormalScale,
    Vector3 EmissiveFactor,
    byte[]? BaseColorTexture,
    byte[]? NormalTexture,
    byte[]? MetallicRoughnessTexture,
    byte[]? EmissiveTexture)
{
    public static readonly EntityPbrMaterial Default = new(
        0.82f, 0.42f, 1f, Vector3.Zero,
        null, null, null, null);
}

/// <summary>
/// CPU-side immutable triangle mesh extracted from glTF, including UV0,
/// per-vertex base-color factors and a PBR material.
/// </summary>
internal sealed record EntityMeshAsset(
    string Name,
    Vector3[] Positions,
    Vector3[] Normals,
    Vector4[] Colors,
    Vector2[] TextureCoordinates,
    EntityPbrMaterial Material,
    Vector3 Size);
