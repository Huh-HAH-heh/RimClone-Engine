using System.Numerics;
using RimClone.Camera.Core;
using RimClone.Engine.Blueprints;
using RimClone.Engine.Destruction;
using RimClone.Engine.Terrain;
using RimClone.Engine.Diagnostics;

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

        BootTrace.Step("Arch.World.Create BEGIN");
        Entities = Arch.Core.World.Create();
        BootTrace.Step("Arch.World.Create DONE");

        BootTrace.Step("StructuralIntegritySystem.ctor BEGIN");
        StructuralIntegrity = new StructuralIntegritySystem(Entities, physics);
        BootTrace.Step("StructuralIntegritySystem.ctor DONE");

        BootTrace.Step("BlueprintSpawner.ctor BEGIN");
        Spawner = new BlueprintSpawner(Entities, physics, StructuralIntegrity);
        BootTrace.Step("BlueprintSpawner.ctor DONE");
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
