using System.Numerics;
using Arch.Core;
using Arch.Core.Extensions;
using Brutal.JoltApi;
using RimClone.Engine.Diagnostics;
using RimClone.Engine.Destruction;
using RimClone.Engine.Simulation;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.Blueprints;

internal sealed class BlueprintSpawner
{
    private readonly Arch.Core.World _entities;
    private readonly TerrainPhysicsWorld _physics;
    private readonly StructuralIntegritySystem _integrity;

    public BlueprintSpawner(
        Arch.Core.World entities,
        TerrainPhysicsWorld physics,
        StructuralIntegritySystem integrity)
    {
        _entities = entities;
        _physics = physics;
        _integrity = integrity;
    }

    public Entity Spawn(
        EntityBlueprint blueprint,
        Vector3 worldPosition,
        Quaternion worldRotation)
    {
        ArgumentNullException.ThrowIfNull(blueprint);
        int nodeCount = blueprint.Nodes.Length;
        var indices = new int[nodeCount];
        for (int i = 0; i < nodeCount; i++)
            indices[i] = i;

        MutableCompoundShape shape = _physics.CreateMutableCompoundShape(
            blueprint, indices, out int[] shapeIndices);

        uint bodyId;
        try
        {
            bodyId = _physics.CreateDynamicCompoundBody(
                shape, blueprint, indices, worldPosition, worldRotation);
            if (bodyId == uint.MaxValue)
                throw new InvalidOperationException("Jolt could not allocate a blueprint body.");
        }
        catch
        {
            shape.Dispose();
            throw;
        }

        int graphHandle = _integrity.AllocateGraphHandle();
        Entity root = default;
        bool rootCreated = false;
        try
        {
            root = _entities.Create(
                new WorldTransform(worldPosition, worldRotation, Vector3.One),
                new PhysicsBodyLink(bodyId, true),
                new StructuralGraphRef(graphHandle));
            rootCreated = true;
        }
        catch
        {
            _physics.DestroyDynamicCompoundBody(bodyId, shape);
            throw;
        }

        var moduleEntities = new Entity[nodeCount];
        int createdModules = 0;
        try
        {
            for (int i = 0; i < nodeCount; i++)
            {
                BlueprintNode node = blueprint.Nodes[i];
                Vector3 scale = node.Size * node.LocalTransform.Scale;
                moduleEntities[i] = _entities.Create(
                    new WorldTransform(
                        worldPosition + Vector3.Transform(node.LocalTransform.Position, worldRotation),
                        Quaternion.Normalize(worldRotation * node.LocalTransform.Rotation),
                        scale),
                    new RenderModuleInstance(
                        root, i, (int)node.Primitive, node.BaseColor));
                createdModules++;
            }

            var graph = new StructuralGraph(
                graphHandle, blueprint, root, bodyId, shape,
                moduleEntities, shapeIndices, initialHp: null, activeNodes: indices);
            _integrity.RegisterGraph(graph);
        }
        catch
        {
            for (int i = 0; i < createdModules; i++)
            {
                Entity module = moduleEntities[i];
                _entities.Destroy(in module);
            }

            if (rootCreated)
                _entities.Destroy(in root);
            _physics.DestroyDynamicCompoundBody(bodyId, shape);
            throw;
        }

        TerrainDiagnostics.Sim(
            $"BLUEPRINT_SPAWNED name={blueprint.Name} nodes={nodeCount} " +
            $"bodyId={bodyId} graph={graphHandle} position={worldPosition}");
        return root;
    }

    internal StructuralGraph? CreateFragment(
        StructuralGraph source,
        ReadOnlySpan<int> component,
        Vector3 worldPosition,
        Quaternion worldRotation,
        Vector3 impulse)
    {
        if (component.IsEmpty)
            return null;

        MutableCompoundShape shape = _physics.CreateMutableCompoundShape(
            source.Blueprint, component, out int[] shapeIndices);
        uint bodyId = uint.MaxValue;
        Entity root = default;
        bool rootCreated = false;
        bool moduleOwnersTransferred = false;

        try
        {
            bodyId = _physics.CreateDynamicCompoundBody(
                shape, source.Blueprint, component, worldPosition, worldRotation);
            if (bodyId == uint.MaxValue)
                throw new InvalidOperationException("Jolt could not allocate a detached compound body.");

            int handle = _integrity.AllocateGraphHandle();
            root = _entities.Create(
                new WorldTransform(worldPosition, worldRotation, Vector3.One),
                new PhysicsBodyLink(bodyId, true),
                new StructuralGraphRef(handle));
            rootCreated = true;

            var modules = (Entity[])source.ModuleEntities.Clone();
            var hp = (float[])source.HitPoints.Clone();
            var active = new int[component.Length];
            for (int i = 0; i < component.Length; i++)
                active[i] = component[i];

            var fragment = new StructuralGraph(
                handle, source.Blueprint, root, bodyId, shape,
                modules, shapeIndices, hp, active);

            _physics.ApplyBodyImpulse(bodyId, impulse);

            moduleOwnersTransferred = true;
            for (int i = 0; i < component.Length; i++)
            {
                int nodeIndex = component[i];
                Entity module = modules[nodeIndex];
                ref RenderModuleInstance render = ref module.Get<RenderModuleInstance>();
                render.Owner = root;
            }
            _integrity.RegisterGraph(fragment);
            return fragment;
        }
        catch (Exception exception)
        {
            if (moduleOwnersTransferred)
            {
                for (int i = 0; i < component.Length; i++)
                {
                    Entity module = source.ModuleEntities[component[i]];
                    ref RenderModuleInstance render = ref module.Get<RenderModuleInstance>();
                    render.Owner = source.Root;
                }
            }

            if (rootCreated)
                _entities.Destroy(in root);
            if (bodyId != uint.MaxValue)
                _physics.DestroyDynamicCompoundBody(bodyId, shape);
            else
                shape.Dispose();

            TerrainDiagnostics.Sim(
                $"FRAGMENT_SPAWN_FAILED graph={source.Handle} nodes={component.Length} " +
                $"error={exception.GetBaseException().Message}");
            return null;
        }
    }
}
