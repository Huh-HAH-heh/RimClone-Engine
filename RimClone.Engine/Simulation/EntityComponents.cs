using System.Numerics;
using System.Runtime.InteropServices;
using Arch.Core;
using RimClone.Engine.Blueprints;
using RimClone.Engine.Terrain;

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

    public EntityRenderData(
        Vector3 position,
        Quaternion rotation,
        Vector3 scale,
        Vector4 baseColor,
        int meshType,
        uint flags)
    {
        Position = position;
        Rotation = rotation;
        Scale = scale;
        BaseColor = baseColor;
        MeshType = meshType;
        Flags = flags;
    }
}

internal sealed class EntitySimulation : IDisposable
{
    private bool _disposed;

    public Arch.Core.World Entities { get; }
    public StructuralIntegritySystem StructuralIntegrity { get; }
    public BlueprintSpawner Spawner { get; }

    public EntitySimulation(TerrainPhysicsWorld physics)
    {
        ArgumentNullException.ThrowIfNull(physics);
        Entities = Arch.Core.World.Create();
        StructuralIntegrity = new StructuralIntegritySystem(Entities, physics);
        Spawner = new BlueprintSpawner(Entities, physics, StructuralIntegrity);
    }

    public void Update() => StructuralIntegrity.SyncTransforms();

    public int CollectRenderInstances(
        in CameraState camera,
        Vector2 viewport,
        float fovDegrees,
        Span<EntityRenderData> destination) =>
        StructuralIntegrity.CollectRenderInstances(camera, viewport, fovDegrees, destination);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        StructuralIntegrity.Dispose();
        Entities.Dispose();
    }
}
