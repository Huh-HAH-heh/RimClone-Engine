using System.Diagnostics;
using RimClone.Engine.Diagnostics;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainLodAdaptiveMesher
{
    private const int MaximumHierarchyNodes = 32_768;
    private const float BaseSurfaceErrorMeters = 0.35f;
    private readonly TerrainSourceHierarchy.SharedNodeCache _sharedNodeCache;
    private readonly TerrainLodTransvoxelMesher _uniformFallback = new();
    private int _tracedBuilds;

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
        bool trace = Interlocked.Increment(ref _tracedBuilds) == 1;
        if (trace)
        {
            TerrainDiagnostics.Checkpoint(
                $"ADAPTIVE_BUILD_BEGIN thread={Environment.CurrentManagedThreadId} " +
                $"version={source.Version} node={command.Node}");
        }

        TerrainSampleBounds nodeBounds = command.Node.Bounds(chunkCells);
        TerrainSampleBounds core = new(
            Math.Clamp(nodeBounds.MinX, 0, source.WidthSamples - 1),
            Math.Clamp(nodeBounds.MinY, 0, source.HeightSamples - 1),
            Math.Clamp(nodeBounds.MinZ, 0, source.DepthSamples - 1),
            Math.Clamp(nodeBounds.MaxX, 0, source.WidthSamples - 1),
            Math.Clamp(nodeBounds.MaxY, 0, source.HeightSamples - 1),
            Math.Clamp(nodeBounds.MaxZ, 0, source.DepthSamples - 1));
        if (core.IsEmpty)
        {
            if (trace)
                TerrainDiagnostics.Checkpoint($"ADAPTIVE_BUILD_EMPTY node={command.Node}");
            return null;
        }

        TerrainSampleBounds query = core.Expand(
            Math.Max(TerrainGrid.MesherHalo, TerrainGrid.AdaptiveHierarchyHaloSamples));

        // The camera selector already chose this node's projected-error LOD.
        // Use that choice as the interior source-cell error budget: distant nodes
        // may retain larger adaptive leaves, while the hierarchy keeps its shared
        // one-metre surface band along page boundaries.
        int selectedStep = 1 << Math.Clamp(command.Node.Lod, 0, 3);
        float maximumSurfaceErrorMeters = BaseSurfaceErrorMeters * selectedStep;

        if (trace)
        {
            TerrainDiagnostics.Checkpoint(
                $"ADAPTIVE_HIERARCHY_BEGIN node={command.Node} query={query} " +
                $"tolerance={maximumSurfaceErrorMeters:0.###}m maxNodes={MaximumHierarchyNodes}");
        }

        long started = Stopwatch.GetTimestamp();
        TerrainHierarchyBuildResult hierarchy = TerrainSourceHierarchy.Build(
            source, query,
            maxNodeCount: MaximumHierarchyNodes,
            minimumLevel: TerrainGrid.AdaptiveMinimumLevel,
            maximumInterpolationErrorMeters: maximumSurfaceErrorMeters,
            forceFineTileBounds: core,
            sharedNodeCache: _sharedNodeCache);
        double hierarchyMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

        if (trace)
        {
            TerrainDiagnostics.Checkpoint(
                $"ADAPTIVE_HIERARCHY_END node={command.Node} nodes={hierarchy.Statistics.GeneratedNodes} " +
                $"leaves={hierarchy.Statistics.LeafNodes} surfaceLeaves={hierarchy.Statistics.SurfaceCandidateLeaves + hierarchy.Statistics.UncertainLeaves} " +
                $"budgetLeaves={hierarchy.Statistics.BudgetLimitedLeaves} stale={hierarchy.IsStale} " +
                $"elapsed={hierarchyMs:0.###}ms");
        }

        if (hierarchy.IsStale || hierarchy.SourceVersion != source.Version)
            return null;

        if (hierarchy.Statistics.BudgetLimitedLeaves > 0)
        {
            if (trace)
                TerrainDiagnostics.Checkpoint($"ADAPTIVE_BUDGET_FALLBACK_BEGIN node={command.Node}");
            TerrainLodMeshPacket? fallback = _uniformFallback.Build(source, command, chunkCells);
            if (trace)
                TerrainDiagnostics.Checkpoint($"ADAPTIVE_BUDGET_FALLBACK_END node={command.Node} triangles={fallback?.TriangleCount ?? 0}");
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
        if (trace)
            TerrainDiagnostics.Checkpoint($"ADAPTIVE_SURFACE_BEGIN node={command.Node} leaves={hierarchy.Leaves.Length}");
        TerrainSurfacePacket? surface = TerrainAdaptiveChunkMesher.BuildRegion(
            source, hierarchy, core, rendererKey, out bool incompleteTopology);
        if (trace)
        {
            TerrainDiagnostics.Checkpoint(
                $"ADAPTIVE_SURFACE_END node={command.Node} " +
                $"triangles={surface?.TriangleCount ?? 0} incomplete={incompleteTopology}");
        }
        if (incompleteTopology)
        {
            if (trace)
                TerrainDiagnostics.Checkpoint($"ADAPTIVE_TOPOLOGY_FALLBACK_BEGIN node={command.Node}");
            TerrainLodMeshPacket? fallback = _uniformFallback.Build(source, command, chunkCells);
            if (trace)
                TerrainDiagnostics.Checkpoint($"ADAPTIVE_TOPOLOGY_FALLBACK_END node={command.Node} triangles={fallback?.TriangleCount ?? 0}");
            if (hierarchyMs >= 20d)
                TerrainDiagnostics.Meshing(
                    $"ADAPTIVE_LOD_TOPOLOGY_FALLBACK node={command.Node} tolerance={maximumSurfaceErrorMeters:0.###}m " +
                    $"nodes={hierarchy.Statistics.GeneratedNodes} hierarchy={hierarchyMs:0.###}ms");
            return fallback;
        }
        if (surface is null)
        {
            if (trace)
                TerrainDiagnostics.Checkpoint($"ADAPTIVE_BUILD_NO_SURFACE node={command.Node}");
            return null;
        }

        if (hierarchyMs >= 20d)
            TerrainDiagnostics.Meshing(
                $"ADAPTIVE_LOD_NODE node={command.Node} tolerance={maximumSurfaceErrorMeters:0.###}m " +
                $"nodes={hierarchy.Statistics.GeneratedNodes} leaves={hierarchy.Statistics.LeafNodes} " +
                $"surfaceLeaves={hierarchy.Statistics.SurfaceCandidateLeaves + hierarchy.Statistics.UncertainLeaves} " +
                $"triangles={surface.TriangleCount} hierarchy={hierarchyMs:0.###}ms");

        TerrainLodMeshPacket packet = new(
            command.Node, command.TransitionMask,
            surface.Positions, surface.Normals, surface.Indices,
            surface.MaterialIds, surface.Flags,
            surface.SourceVersion, surface.GeometryHash);
        if (trace)
        {
            TerrainDiagnostics.Checkpoint(
                $"ADAPTIVE_BUILD_END node={command.Node} triangles={packet.TriangleCount}");
        }
        return packet;
    }
}
