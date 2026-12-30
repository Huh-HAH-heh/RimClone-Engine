using System.Numerics;
using Arch.Core.Extensions;
using RimClone.Engine.Diagnostics;
using RimClone.Engine.Simulation;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.Destruction;

/// <summary>
/// Owns voxel-welded grid support. Static grids stay out of the dynamic solver
/// until every surviving anchor has lost SDF contact.
/// </summary>
internal sealed class GridSystem
{
    private readonly TerrainPhysicsWorld _physics;
    private long _lastTerrainRevision = -1;

    public GridSystem(TerrainPhysicsWorld physics) => _physics = physics;

    public bool BeginFrame()
    {
        long revision = _physics.TerrainSourceVersion;
        if (revision == _lastTerrainRevision)
            return false;
        _lastTerrainRevision = revision;
        return true;
    }

    public void RefreshSupport(StructuralGraph graph, string reason)
    {
        if (graph.ActiveNodeCount == 0 ||
            graph.Blueprint.IsUnit ||
            !_physics.IsStaticCompoundBody(graph.BodyId))
            return;

        _physics.GetBodyTransform(
            graph.BodyId, out Vector3 bodyPosition, out Quaternion bodyRotation);
        if (_physics.HasTerrainAnchorContact(
                graph.Blueprint, graph.Active, bodyPosition, bodyRotation))
            return;

        if (!_physics.SetCompoundBodyDynamic(graph.BodyId))
            return;

        ref PhysicsBodyLink bodyLink = ref graph.Root.Get<PhysicsBodyLink>();
        bodyLink.IsDynamic = true;
        TerrainDiagnostics.Sim(
            $"GRID_DETACHED body={graph.BodyId} graph={graph.Handle} " +
            $"reason={reason} motion=Dynamic activation=Activate");
    }
}
