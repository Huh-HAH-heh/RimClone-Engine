using System.Diagnostics;
using RimClone.Engine.Diagnostics;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainLodAdaptiveMesher
{
    private const int MaximumHierarchyNodes = 32_768;
    private const float BaseSurfaceErrorMeters = 0.35f;
    private readonly TerrainSourceHierarchy.SharedNodeCache _sharedNodeCache;
    private readonly TerrainLodTransvoxelMesher _uniformFallback = new();

    public TerrainLodAdaptiveMesher(TerrainSourceHierarchy.SharedNodeCache sharedNodeCache)
    {
        _sharedNodeCache = sharedNodeCache ??
            throw new ArgumentNullException(nameof(sharedNodeCache));
    }

    public TerrainLodMeshPacket? Build(
        TerrainTileSnapshot source,
        TerrainLodDrawCommand command,
        int chunkCells)
    {
        ArgumentNullException.ThrowIfNull(source);
        TerrainSampleBounds nodeBounds = command.Node.Bounds(chunkCells);
        TerrainSampleBounds core = new(
            Math.Clamp(nodeBounds.MinX, 0, source.WidthSamples - 1),
            Math.Clamp(nodeBounds.MinY, 0, source.HeightSamples - 1),
            Math.Clamp(nodeBounds.MinZ, 0, source.DepthSamples - 1),
            Math.Clamp(nodeBounds.MaxX, 0, source.WidthSamples - 1),
            Math.Clamp(nodeBounds.MaxY, 0, source.HeightSamples - 1),
            Math.Clamp(nodeBounds.MaxZ, 0, source.DepthSamples - 1));
        if (core.IsEmpty)
            return null;

        TerrainSampleBounds query = core.Expand(
            Math.Max(TerrainGrid.MesherHalo, TerrainGrid.AdaptiveHierarchyHaloSamples));

        // The camera selector already chose this node's projected-error LOD.
        // Use that choice as the interior source-cell error budget: distant nodes
        // may retain larger adaptive leaves, while the hierarchy keeps its shared
        // one-metre surface band along page boundaries.
        int selectedStep = 1 << Math.Clamp(command.Node.Lod, 0, 3);
        float maximumSurfaceErrorMeters = BaseSurfaceErrorMeters * selectedStep;

        long started = Stopwatch.GetTimestamp();
        TerrainHierarchyBuildResult hierarchy = TerrainSourceHierarchy.Build(
            source, query,
            maxNodeCount: MaximumHierarchyNodes,
            minimumLevel: TerrainGrid.AdaptiveMinimumLevel,
            maximumInterpolationErrorMeters: maximumSurfaceErrorMeters,
            forceFineTileBounds: core,
            sharedNodeCache: _sharedNodeCache);
        double hierarchyMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

        if (hierarchy.IsStale || hierarchy.SourceVersion != source.Version)
            return null;

        if (hierarchy.Statistics.BudgetLimitedLeaves > 0)
        {
            TerrainLodMeshPacket? fallback = _uniformFallback.Build(source, command, chunkCells);
            if (hierarchyMs >= 20d)
                TerrainDiagnostics.Meshing(
                    $"ADAPTIVE_LOD_FALLBACK node={command.Node} tolerance={maximumSurfaceErrorMeters:0.###}m " +
                    $"nodes={hierarchy.Statistics.GeneratedNodes} " +
                    $"budgetLeaves={hierarchy.Statistics.BudgetLimitedLeaves} " +
                    $"hierarchy={hierarchyMs:0.###}ms");
            return fallback;
        }

        TerrainChunkCoord rendererKey = TerrainLodPacketAdapter.GetRendererKey(
            command.Node, command.TransitionMask);
        TerrainSurfacePacket? surface = TerrainAdaptiveChunkMesher.BuildRegion(
            source, hierarchy, core, rendererKey, out bool incompleteTopology);
        if (incompleteTopology)
        {
            TerrainLodMeshPacket? fallback = _uniformFallback.Build(source, command, chunkCells);
            if (hierarchyMs >= 20d)
                TerrainDiagnostics.Meshing(
                    $"ADAPTIVE_LOD_TOPOLOGY_FALLBACK node={command.Node} tolerance={maximumSurfaceErrorMeters:0.###}m " +
                    $"nodes={hierarchy.Statistics.GeneratedNodes} hierarchy={hierarchyMs:0.###}ms");
            return fallback;
        }
        if (surface is null)
            return null;

        if (hierarchyMs >= 20d)
            TerrainDiagnostics.Meshing(
                $"ADAPTIVE_LOD_NODE node={command.Node} tolerance={maximumSurfaceErrorMeters:0.###}m " +
                $"nodes={hierarchy.Statistics.GeneratedNodes} leaves={hierarchy.Statistics.LeafNodes} " +
                $"surfaceLeaves={hierarchy.Statistics.SurfaceCandidateLeaves + hierarchy.Statistics.UncertainLeaves} " +
                $"triangles={surface.TriangleCount} hierarchy={hierarchyMs:0.###}ms");

        return new TerrainLodMeshPacket(
            command.Node, command.TransitionMask,
            surface.Positions, surface.Normals, surface.Indices,
            surface.MaterialIds, surface.Flags,
            surface.SourceVersion, surface.GeometryHash);
    }
}
