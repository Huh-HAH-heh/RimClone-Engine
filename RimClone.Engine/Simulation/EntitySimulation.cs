using System.Numerics;
using RimClone.Camera.Core;
using RimClone.Engine.Blueprints;
using RimClone.Engine.Destruction;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.Simulation;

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
