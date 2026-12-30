using System.Numerics;
using Arch.Core;
using Arch.Core.Extensions;
using Brutal.JoltApi;
using RimClone.Camera.Core;
using RimClone.Engine.Blueprints;
using RimClone.Engine.Diagnostics;
using RimClone.Engine.Simulation;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.Destruction;

internal sealed class StructuralGraph
{
    public int Handle { get; }
    public EntityBlueprint Blueprint { get; }
    public Entity Root { get; }
    public uint BodyId { get; }
    public MutableCompoundShape Shape { get; }
    public Entity[] ModuleEntities { get; }
    public float[] HitPoints { get; }
    public bool[] Active { get; }
    public bool[] OwnsModule { get; }
    public int[] ShapeIndices { get; }
    public bool[] Visited { get; }
    public int[] Queue { get; }
    public int ActiveNodeCount { get; set; }

    public StructuralGraph(
        int handle,
        EntityBlueprint blueprint,
        Entity root,
        uint bodyId,
        MutableCompoundShape shape,
        Entity[] moduleEntities,
        int[] shapeIndices,
        float[]? initialHp,
        ReadOnlySpan<int> activeNodes)
    {
        Handle = handle;
        Blueprint = blueprint;
        Root = root;
        BodyId = bodyId;
        Shape = shape;
        ModuleEntities = moduleEntities;
        ShapeIndices = shapeIndices;
        HitPoints = initialHp is null ? new float[blueprint.Nodes.Length] : (float[])initialHp.Clone();
        Active = new bool[blueprint.Nodes.Length];
        OwnsModule = new bool[blueprint.Nodes.Length];
        Visited = new bool[blueprint.Nodes.Length];
        Queue = new int[blueprint.Nodes.Length];

        if (initialHp is null)
        {
            for (int i = 0; i < blueprint.Nodes.Length; i++)
                HitPoints[i] = blueprint.Nodes[i].MaxHp;
        }

        for (int i = 0; i < activeNodes.Length; i++)
        {
            int node = activeNodes[i];
            Active[node] = true;
            OwnsModule[node] = true;
            ActiveNodeCount++;
        }
    }
}

internal sealed class StructuralIntegritySystem : IDisposable
{
    private readonly Arch.Core.World _entities;
    private readonly TerrainPhysicsWorld _physics;
    private readonly BlueprintSpawner _spawner;
    private readonly GridSystem _gridSystem;
    private readonly List<StructuralGraph> _graphs = new(64);
    private int _nextGraphHandle;
    private bool _disposed;
    private int _renderCollectFrames;
    private long _renderCollectCandidates;
    private long _renderCollectInstances;
    private long _renderCollectCapacityDrops;

    public int GraphCount => _graphs.Count;

    public int ActiveNodeCount
    {
        get
        {
            int total = 0;
            for (int i = 0; i < _graphs.Count; i++)
                total += _graphs[i].ActiveNodeCount;
            return total;
        }
    }

    public StructuralIntegritySystem(Arch.Core.World entities, TerrainPhysicsWorld physics)
    {
        _entities = entities;
        _physics = physics;
        _gridSystem = new GridSystem(physics);
        _spawner = new BlueprintSpawner(entities, physics, this);
    }

    internal int AllocateGraphHandle() => ++_nextGraphHandle;

    internal void RegisterGraph(StructuralGraph graph) => _graphs.Add(graph);

    public void SyncTransforms()
    {
        bool terrainChanged = _gridSystem.BeginFrame();

        for (int graphIndex = 0; graphIndex < _graphs.Count; graphIndex++)
        {
            StructuralGraph graph = _graphs[graphIndex];
            if (graph.ActiveNodeCount == 0)
                continue;

            _physics.GetBodyTransform(graph.BodyId, out Vector3 bodyPosition, out Quaternion bodyRotation);
            if (terrainChanged)
                _gridSystem.RefreshSupport(graph, "terrain-edit");
            ref WorldTransform rootTransform = ref graph.Root.Get<WorldTransform>();
            rootTransform.Position = bodyPosition;
            rootTransform.Rotation = bodyRotation;

            BlueprintNode[] nodes = graph.Blueprint.Nodes;
            for (int nodeIndex = 0; nodeIndex < nodes.Length; nodeIndex++)
            {
                if (!graph.Active[nodeIndex])
                    continue;

                Entity module = graph.ModuleEntities[nodeIndex];
                if (!graph.OwnsModule[nodeIndex])
                    continue;

                BlueprintNode node = nodes[nodeIndex];
                ref WorldTransform transform = ref module.Get<WorldTransform>();
                transform.Position = bodyPosition +
                    Vector3.Transform(node.LocalTransform.Position, bodyRotation);
                transform.Rotation = Quaternion.Normalize(bodyRotation * node.LocalTransform.Rotation);
                transform.Scale = node.Size * node.LocalTransform.Scale;
            }
        }
    }

    public int ApplyExplosion(
        Vector3 center,
        float radius,
        float damage,
        float impulseStrength)
    {
        if (radius <= 0f || damage <= 0f || _graphs.Count == 0)
            return 0;

        float radiusSquared = radius * radius;
        int initialGraphCount = _graphs.Count;
        int affectedNodes = 0;

        for (int graphIndex = initialGraphCount - 1; graphIndex >= 0; graphIndex--)
        {
            StructuralGraph graph = _graphs[graphIndex];
            if (graph.ActiveNodeCount == 0)
                continue;

            _physics.GetBodyTransform(graph.BodyId, out Vector3 bodyPosition, out Quaternion bodyRotation);
            int destroyed = 0;
            bool unitDofsUnlocked = false;
            BlueprintNode[] nodes = graph.Blueprint.Nodes;

            for (int nodeIndex = 0; nodeIndex < nodes.Length; nodeIndex++)
            {
                if (!graph.Active[nodeIndex])
                    continue;

                Vector3 nodePosition = bodyPosition +
                    Vector3.Transform(nodes[nodeIndex].LocalTransform.Position, bodyRotation);
                float distanceSquared = Vector3.DistanceSquared(nodePosition, center);
                if (distanceSquared > radiusSquared)
                    continue;

                if (graph.Blueprint.IsUnit && !unitDofsUnlocked)
                {
                    _physics.UnlockBodyRotation(graph.BodyId);
                    unitDofsUnlocked = true;
                }

                float falloff = 1f - MathF.Sqrt(distanceSquared) / radius;
                float nodeDamage = damage * MathF.Max(0.15f, falloff);
                if (DamageNode(graph, nodeIndex, nodeDamage))
                    destroyed++;
                affectedNodes++;
            }

            if (destroyed > 0)
            {
                int fragments = DetachDisconnected(graph, center, impulseStrength);
                TerrainDiagnostics.Sim(
                    $"STRUCTURAL_COLLAPSE graph={graph.Handle} blueprint={graph.Blueprint.Name} " +
                    $"destroyed={destroyed} detachedFragments={fragments} activeNodes={graph.ActiveNodeCount}");
            }

            if (graph.ActiveNodeCount > 0)
                _gridSystem.RefreshSupport(graph, "explosion-anchor-damage");

            if (graph.ActiveNodeCount == 0)
                RemoveGraph(graphIndex);
        }

        if (affectedNodes == 0)
            TerrainDiagnostics.Sim(
                $"EXPLOSION_NO_TARGET position={center} radius={radius:0.##}m");
        return affectedNodes;
    }

    public bool ApplyNodeDamage(
        int graphHandle,
        int nodeIndex,
        float damage,
        Vector3 impulse)
    {
        if (graphHandle <= 0 || nodeIndex < 0 || damage <= 0f)
            return false;

        StructuralGraph? graph = null;
        for (int i = 0; i < _graphs.Count; i++)
        {
            if (_graphs[i].Handle == graphHandle)
            {
                graph = _graphs[i];
                break;
            }
        }

        if (graph is null || (uint)nodeIndex >= (uint)graph.Blueprint.Nodes.Length ||
            !graph.Active[nodeIndex])
            return false;

        _physics.GetBodyTransform(graph.BodyId, out Vector3 bodyPosition, out Quaternion bodyRotation);
        Vector3 nodePosition = bodyPosition + Vector3.Transform(
            graph.Blueprint.Nodes[nodeIndex].LocalTransform.Position,
            bodyRotation);

        if (graph.Blueprint.IsUnit)
            _physics.UnlockBodyRotation(graph.BodyId);
        bool destroyed = DamageNode(graph, nodeIndex, damage);
        if (destroyed)
        {
            int fragments = DetachDisconnected(graph, nodePosition, impulse.Length());
            TerrainDiagnostics.Sim(
                $"STRUCTURAL_COLLAPSE graph={graph.Handle} blueprint={graph.Blueprint.Name} " +
                $"node={nodeIndex} destroyed=1 detachedFragments={fragments} " +
                $"activeNodes={graph.ActiveNodeCount}");
        }
        else if (impulse.LengthSquared() > 1e-5f)
            _physics.ApplyBodyImpulse(graph.BodyId, impulse);

        if (graph.ActiveNodeCount > 0)
            _gridSystem.RefreshSupport(graph, "node-damage");
        if (graph.ActiveNodeCount == 0)
        {
            int graphIndex = _graphs.IndexOf(graph);
            if (graphIndex >= 0)
                RemoveGraph(graphIndex);
        }

        return true;
    }

    public bool ApplyHit(
        Vector3 hitPosition,
        float searchRadius,
        float damage,
        Vector3 impulse)
    {
        if (searchRadius <= 0f || damage <= 0f)
            return false;

        float bestDistanceSquared = searchRadius * searchRadius;
        StructuralGraph? bestGraph = null;
        int bestNode = -1;

        for (int graphIndex = 0; graphIndex < _graphs.Count; graphIndex++)
        {
            StructuralGraph graph = _graphs[graphIndex];
            if (graph.ActiveNodeCount == 0)
                continue;

            _physics.GetBodyTransform(graph.BodyId, out Vector3 bodyPosition, out Quaternion bodyRotation);
            BlueprintNode[] nodes = graph.Blueprint.Nodes;
            for (int nodeIndex = 0; nodeIndex < nodes.Length; nodeIndex++)
            {
                if (!graph.Active[nodeIndex])
                    continue;

                Vector3 nodePosition = bodyPosition +
                    Vector3.Transform(nodes[nodeIndex].LocalTransform.Position, bodyRotation);
                float distanceSquared = Vector3.DistanceSquared(nodePosition, hitPosition);
                if (distanceSquared < bestDistanceSquared)
                {
                    bestDistanceSquared = distanceSquared;
                    bestGraph = graph;
                    bestNode = nodeIndex;
                }
            }
        }

        if (bestGraph is null || bestNode < 0)
        {
            TerrainDiagnostics.Sim($"SHOT_NO_TARGET position={hitPosition} radius={searchRadius:0.##}m");
            return false;
        }

        if (bestGraph.Blueprint.IsUnit)
            _physics.UnlockBodyRotation(bestGraph.BodyId);
        bool destroyed = DamageNode(bestGraph, bestNode, damage);
        if (destroyed)
        {
            int fragments = DetachDisconnected(bestGraph, hitPosition, impulse.Length());
            TerrainDiagnostics.Sim(
                $"STRUCTURAL_COLLAPSE graph={bestGraph.Handle} blueprint={bestGraph.Blueprint.Name} " +
                $"destroyed=1 detachedFragments={fragments} activeNodes={bestGraph.ActiveNodeCount}");
        }

        if (bestGraph.ActiveNodeCount == 0)
        {
            int index = _graphs.IndexOf(bestGraph);
            if (index >= 0)
                RemoveGraph(index);
        }
        else
        {
            _physics.ApplyBodyImpulse(bestGraph.BodyId, impulse);
            _gridSystem.RefreshSupport(bestGraph, "shot-anchor-damage");
        }

        TerrainDiagnostics.Sim(
            $"SHOT_APPLIED graph={bestGraph.Handle} node={bestNode} " +
            $"damage={damage:0.##} destroyed={destroyed} activeNodes={bestGraph.ActiveNodeCount}");
        return true;
    }

    private bool DamageNode(StructuralGraph graph, int nodeIndex, float damage)
    {
        if (!graph.Active[nodeIndex] || damage <= 0f)
            return false;

        graph.HitPoints[nodeIndex] = MathF.Max(0f, graph.HitPoints[nodeIndex] - damage);
        Entity module = graph.ModuleEntities[nodeIndex];
        if (graph.OwnsModule[nodeIndex])
        {
            ref RenderModuleInstance render = ref module.Get<RenderModuleInstance>();
            if (graph.HitPoints[nodeIndex] <= 0f)
                render.Flags |= RenderModuleInstance.Destroyed;
            else
                render.Flags |= RenderModuleInstance.Damaged;
        }

        if (graph.HitPoints[nodeIndex] > 0f)
            return false;

        RemoveNodeShape(graph, nodeIndex);
        graph.Active[nodeIndex] = false;
        graph.ActiveNodeCount--;
        // Keep the child entity with its Destroyed bit set until its owning graph
        // is released; the renderer filters inactive nodes and diagnostics can inspect it.

        TerrainDiagnostics.Sim(
            $"NODE_DESTROYED graph={graph.Handle} node={nodeIndex} " +
            $"blueprint={graph.Blueprint.Name}");
        return true;
    }

    private int DetachDisconnected(
        StructuralGraph graph,
        Vector3 explosionCenter,
        float impulseStrength)
    {
        if (graph.ActiveNodeCount == 0)
            return 0;

        Array.Clear(graph.Visited);
        bool hasSurvivingAnchor = false;
        for (int node = 0; node < graph.Blueprint.Nodes.Length; node++)
        {
            if (!graph.Active[node] || !graph.Blueprint.Nodes[node].IsAnchor ||
                graph.Visited[node])
                continue;
            hasSurvivingAnchor = true;
            Flood(graph, node);
        }

        // Losing the final anchor detaches the whole remaining grid as one
        // rigid body. Do not fragment every connected component before the
        // GridSystem can switch this same MutableCompoundShape to Dynamic.
        if (!hasSurvivingAnchor)
            return 0;

        _physics.GetBodyTransform(graph.BodyId, out Vector3 bodyPosition, out Quaternion bodyRotation);
        int fragments = 0;

        for (int node = 0; node < graph.Blueprint.Nodes.Length; node++)
        {
            if (!graph.Active[node] || graph.Visited[node])
                continue;

            int componentCount = Flood(graph, node);
            if (componentCount == 0)
                continue;

            Vector3 center = Vector3.Zero;
            for (int i = 0; i < componentCount; i++)
            {
                int componentNode = graph.Queue[i];
                center += bodyPosition + Vector3.Transform(
                    graph.Blueprint.Nodes[componentNode].LocalTransform.Position,
                    bodyRotation);
            }
            center /= componentCount;

            Vector3 direction = center - explosionCenter;
            if (direction.LengthSquared() < 1e-6f)
                direction = Vector3.UnitY;
            else
                direction = Vector3.Normalize(direction);
            Vector3 impulse = direction * MathF.Max(1f, impulseStrength);

            StructuralGraph? fragment = _spawner.CreateFragment(
                graph, graph.Queue.AsSpan(0, componentCount),
                bodyPosition, bodyRotation, impulse);
            if (fragment is null)
                continue;

            RemoveTransferredShapes(graph, graph.Queue.AsSpan(0, componentCount));
            fragments++;
        }

        return fragments;
    }

    private static int Flood(StructuralGraph graph, int start)
    {
        int head = 0;
        int tail = 0;
        graph.Queue[tail++] = start;
        graph.Visited[start] = true;

        while (head < tail)
        {
            int current = graph.Queue[head++];
            int[] neighbours = graph.Blueprint.Neighbours[current];
            for (int i = 0; i < neighbours.Length; i++)
            {
                int neighbour = neighbours[i];
                if (!graph.Active[neighbour] || graph.Visited[neighbour])
                    continue;
                graph.Visited[neighbour] = true;
                graph.Queue[tail++] = neighbour;
            }
        }

        return tail;
    }

    private void RemoveNodeShape(StructuralGraph graph, int nodeIndex)
    {
        int shapeIndex = graph.ShapeIndices[nodeIndex];
        if (shapeIndex < 0)
            return;

        if (!_physics.RemoveCompoundSubShape(graph.BodyId, graph.Shape, checked((uint)shapeIndex)))
            throw new InvalidOperationException(
                $"Jolt refused to remove graph {graph.Handle} node shape {shapeIndex}.");

        for (int i = 0; i < graph.ShapeIndices.Length; i++)
        {
            int current = graph.ShapeIndices[i];
            if (current > shapeIndex)
                graph.ShapeIndices[i] = current - 1;
        }
        graph.ShapeIndices[nodeIndex] = -1;
    }

    private void RemoveTransferredShapes(StructuralGraph graph, ReadOnlySpan<int> component)
    {
        for (int remaining = component.Length; remaining > 0; remaining--)
        {
            int selectedNode = -1;
            int largestShapeIndex = -1;
            for (int i = 0; i < component.Length; i++)
            {
                int node = component[i];
                int index = graph.ShapeIndices[node];
                if (index > largestShapeIndex)
                {
                    largestShapeIndex = index;
                    selectedNode = node;
                }
            }

            if (selectedNode < 0)
                break;

            RemoveNodeShape(graph, selectedNode);
            graph.Active[selectedNode] = false;
            graph.ActiveNodeCount--;
            graph.OwnsModule[selectedNode] = false;
            graph.ModuleEntities[selectedNode] = default;
        }
    }

    private void RemoveGraph(int index)
    {
        StructuralGraph graph = _graphs[index];
        _physics.DestroyDynamicCompoundBody(graph.BodyId, graph.Shape);
        Entity root = graph.Root;
        _entities.Destroy(root);
        for (int node = 0; node < graph.ModuleEntities.Length; node++)
        {
            if (!graph.OwnsModule[node])
                continue;
            Entity module = graph.ModuleEntities[node];
            _entities.Destroy(module);
            graph.OwnsModule[node] = false;
        }
        _graphs.RemoveAt(index);
    }

    public int CollectRenderInstances(
        in CameraState camera,
        Vector2 viewport,
        float fovDegrees,
        Span<EntityRenderData> destination)
    {
        // Instance visibility is clipped by the Vulkan vertex shader. Upload
        // all live modules here instead of risking false CPU frustum rejection
        // from a camera-basis mismatch; the entity counts are small and bounded.
        _ = camera;
        _ = viewport;
        _ = fovDegrees;

        if (destination.IsEmpty)
            return 0;

        int count = 0;
        int candidates = 0;
        int capacityDrops = 0;

        for (int graphIndex = 0; graphIndex < _graphs.Count; graphIndex++)
        {
            StructuralGraph graph = _graphs[graphIndex];
            for (int node = 0; node < graph.ModuleEntities.Length; node++)
            {
                if (!graph.Active[node] || !graph.OwnsModule[node])
                    continue;

                Entity entity = graph.ModuleEntities[node];
                ref RenderModuleInstance render = ref entity.Get<RenderModuleInstance>();
                if ((render.Flags & RenderModuleInstance.Destroyed) != 0)
                    continue;

                candidates++;
                if (count >= destination.Length)
                {
                    capacityDrops++;
                    continue;
                }

                ref WorldTransform transform = ref entity.Get<WorldTransform>();
                destination[count++] = new EntityRenderData(
                    transform.Position,
                    transform.Rotation,
                    transform.Scale,
                    render.BaseColor,
                    render.MeshType,
                    render.Flags,
                    unchecked((uint)render.Owner.Id),
                    checked((uint)render.NodeIndex));
            }
        }

        _renderCollectFrames++;
        _renderCollectCandidates += candidates;
        _renderCollectInstances += count;
        _renderCollectCapacityDrops += capacityDrops;
        if (_renderCollectFrames >= 120)
        {
            TerrainDiagnostics.Sim(
                $"ENTITY_RENDER_COLLECT_WINDOW frames={_renderCollectFrames} graphs={_graphs.Count} " +
                $"activeNodes={ActiveNodeCount} candidates={_renderCollectCandidates} " +
                $"instances={_renderCollectInstances} capacityDrops={_renderCollectCapacityDrops}");
            _renderCollectFrames = 0;
            _renderCollectCandidates = 0;
            _renderCollectInstances = 0;
            _renderCollectCapacityDrops = 0;
        }

        return count;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        for (int i = _graphs.Count - 1; i >= 0; i--)
            RemoveGraph(i);
    }
}
