using System.Diagnostics;
using System.Numerics;

using RimClone.Engine.Diagnostics;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainWorldScene
{
    // Mesh density is chosen by the adaptive source hierarchy, not camera distance.
    private const int DetailRadiusTiles = 2;
    private const int MaxTilesPerBuildBatch = 4;
    private const int AdaptiveMinimumLevel = 1;
    private const float AdaptiveMaximumErrorMeters = 0.35f;

    private readonly TerrainWorldData _world;
    private readonly Dictionary<TerrainChunkCoord, TerrainSurfacePacket> _detailPackets = new();
    private readonly HashSet<TerrainChunkCoord> _knownDetailTiles = new();
    private readonly HashSet<TerrainChunkCoord> _dirtyDetailTiles = new();
    private readonly Dictionary<TerrainChunkCoord, long> _tileGenerations = new();
    private readonly List<TerrainEditMarker> _recentEditMarkers = new(12);
    private TerrainSurfacePacket? _editMarkerPacket;
    private long _editMarkerRevision;

    private TerrainChunkCoord[] _detailCoordinates = [];
    private HashSet<TerrainChunkCoord> _desiredDetailTiles = [];
    private Task<TerrainDetailBatch>? _pendingDetailBuild;
    private int _detailCenterTileX = int.MinValue;
    private int _detailCenterTileZ = int.MinValue;
    private long _nextTileGeneration;
    private TerrainAdaptiveBuildStatistics _lastAdaptiveStatistics;

    public TerrainStorageStatistics StorageStatistics => _world.GetStorageStatistics();
    public TerrainAdaptiveBuildStatistics AdaptiveStatistics => _lastAdaptiveStatistics;
    public TerrainBaseDensityCacheStatistics BaseDensityCacheStatistics => _world.BaseDensityCacheStatistics;
    internal TerrainWorldData WorldForRaycast => _world;
    public bool UseDetailedSurface => true;
    public bool IsBuildingDetail => _pendingDetailBuild is not null;
    public bool IsBuildingOverview => false;
    public bool CanEdit => true;
    public long EditMarkerRevision => _editMarkerRevision;
    public TerrainSurfacePacket? EditMarkerPacket
    {
        get
        {
            if (_recentEditMarkers.Count == 0)
                return null;

            if (_editMarkerPacket is null ||
                _editMarkerPacket.SourceVersion != _editMarkerRevision)
            {
                _editMarkerPacket = TerrainEditMarkerBuilder.Build(
                    _world.OriginMeters,
                    _recentEditMarkers.ToArray(),
                    _editMarkerRevision);
            }

            return _editMarkerPacket;
        }
    }
    public int RecentEditMarkerCount => _recentEditMarkers.Count;
    public float ActiveMeshStepMeters => TerrainGrid.SampleSpacingMeters * (1 << AdaptiveMinimumLevel);

    public Vector4 DetailBounds
    {
        get
        {
            if (_detailCoordinates.Length == 0)
                return Vector4.Zero;

            int minTileX = int.MaxValue, minTileZ = int.MaxValue;
            int maxTileX = int.MinValue, maxTileZ = int.MinValue;

            foreach (TerrainChunkCoord coordinate in _detailCoordinates)
            {
                minTileX = Math.Min(minTileX, coordinate.X);
                minTileZ = Math.Min(minTileZ, coordinate.Z);
                maxTileX = Math.Max(maxTileX, coordinate.X);
                maxTileZ = Math.Max(maxTileZ, coordinate.Z);
            }

            int minSampleX = minTileX * TerrainGrid.RenderTileCells;
            int minSampleZ = minTileZ * TerrainGrid.RenderTileCells;
            int maxSampleX = Math.Min((maxTileX + 1) * TerrainGrid.RenderTileCells, _world.WidthCells);
            int maxSampleZ = Math.Min((maxTileZ + 1) * TerrainGrid.RenderTileCells, _world.DepthCells);
            float spacing = TerrainGrid.SampleSpacingMeters;

            return new Vector4(
                _world.OriginMeters.X + minSampleX * spacing,
                _world.OriginMeters.Z + minSampleZ * spacing,
                _world.OriginMeters.X + maxSampleX * spacing,
                _world.OriginMeters.Z + maxSampleZ * spacing);
        }
    }

    public Vector2 DetailYBounds
    {
        get
        {
            if (_detailCoordinates.Length == 0)
                return Vector2.Zero;

            int minTileY = int.MaxValue;
            int maxTileY = int.MinValue;
            foreach (TerrainChunkCoord coordinate in _detailCoordinates)
            {
                minTileY = Math.Min(minTileY, coordinate.Y);
                maxTileY = Math.Max(maxTileY, coordinate.Y);
            }

            float spacing = TerrainGrid.SampleSpacingMeters;
            return new Vector2(
                _world.OriginMeters.Y +
                (minTileY * TerrainGrid.RenderTileCells - 1) * spacing,
                _world.OriginMeters.Y +
                Math.Min((maxTileY + 1) * TerrainGrid.RenderTileCells, _world.HeightCells) * spacing);
        }
    }

    public bool ContainsDetailPosition(Vector3 position)
    {
        Vector4 bounds = DetailBounds;
        Vector2 verticalBounds = DetailYBounds;
        return _detailCoordinates.Length > 0 &&
            position.X >= bounds.X && position.X <= bounds.Z &&
            position.Z >= bounds.Y && position.Z <= bounds.W &&
            position.Y >= verticalBounds.X && position.Y <= verticalBounds.Y;
    }

    public TerrainMeshStatistics MeshStatistics
    {
        get
        {
            long vertices = 0;
            long triangles = 0;
            long cpuBytes = 0;

            foreach (TerrainSurfacePacket packet in _detailPackets.Values)
            {
                vertices += packet.Positions.Length;
                triangles += packet.TriangleCount;
                cpuBytes += TerrainSurfaceCache.GetPacketBytes(packet);
            }

            return new TerrainMeshStatistics(
                _knownDetailTiles.Count,
                _detailPackets.Count,
                vertices,
                triangles,
                cpuBytes);
        }
    }

    public long SurfaceTriangleCount => MeshStatistics.Triangles;
    public long SurfaceVertexCount => MeshStatistics.Vertices;

    public TerrainWorldScene()
    {
        _world = TerrainWorldData.CreateDefault();
    }

    // BuildInitial intentionally returns no overview packet. UpdateDetail builds
    // adaptive source leaves and extracts the surface directly from those leaves.
    public TerrainSurfacePacket[] BuildInitial() => [];

    public bool ApplyBrush(
        ITerrainBrush brush,
        in TerrainBrushStroke stroke,
        out TerrainSampleBounds changedBounds)
    {
        ArgumentNullException.ThrowIfNull(brush);
        changedBounds = TerrainSampleBounds.Empty;

        long started = Stopwatch.GetTimestamp();
        long beforeVersion = _world.Version;
        changedBounds = brush.Apply(_world, stroke);
        double elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (changedBounds.IsEmpty)
        {
            TerrainDiagnostics.Editor(
                $"STROKE_NO_CHANGE brush={brush.Name} version={beforeVersion} elapsed={elapsedMs:0.###}ms");
            return true;
        }

        InvalidateVisibleTiles(changedBounds);
        _recentEditMarkers.Add(new TerrainEditMarker(
            stroke.Center,
            stroke.RadiusMeters,
            changedBounds,
            brush.Name,
            _world.Version));
        if (_recentEditMarkers.Count > 12)
            _recentEditMarkers.RemoveAt(0);

        _editMarkerRevision++;
        _editMarkerPacket = null;

        TerrainDiagnostics.Editor(
            $"STROKE_COMMITTED brush={brush.Name} version={beforeVersion}->{_world.Version} " +
            $"bounds={changedBounds} edit={elapsedMs:0.###}ms dirtyTiles={_dirtyDetailTiles.Count} " +
            $"markerRevision={_editMarkerRevision} recentMarkers={_recentEditMarkers.Count}");
        return true;
    }

    public TerrainSurfaceChangeSet UpdateDetail(
        Vector3 target,
        float cameraDistance,
        bool forceDetail = false,
        bool editingActive = false)
    {
        // Distance never selects a different geometry representation. Keep
        // the old parameters for compatibility with current call sites.
        _ = cameraDistance;
        _ = forceDetail;
        _ = editingActive;

        var updated = new List<TerrainSurfacePacket>();
        var removed = new List<TerrainChunkCoord>();

        if (_pendingDetailBuild is { IsCompleted: true } completedBuild)
        {
            TerrainDetailBatch batch = completedBuild.GetAwaiter().GetResult();
            _pendingDetailBuild = null;
            _lastAdaptiveStatistics = batch.AdaptiveStatistics;

            TerrainDiagnostics.Meshing(
                $"SOURCE_BATCH_APPLY tiles={batch.Coordinates.Length} " +
                $"packets={batch.Packets.Count(packet => packet is not null)} " +
                $"triangles={batch.Packets.Sum(packet => (long)(packet?.TriangleCount ?? 0))} " +
                $"dirtyBefore={_dirtyDetailTiles.Count}");

            for (int i = 0; i < batch.Coordinates.Length; i++)
            {
                TerrainChunkCoord coordinate = batch.Coordinates[i];
                if (!_desiredDetailTiles.Contains(coordinate))
                    continue;

                long currentGeneration = GetTileGeneration(coordinate);
                bool stale = batch.Generations[i] != currentGeneration;
                TerrainSurfacePacket? packet = batch.Packets[i];

                // An empty stale result must not erase a still-valid old mesh.
                if (stale && packet is null)
                {
                    if (!_detailPackets.ContainsKey(coordinate))
                        _knownDetailTiles.Remove(coordinate);

                    _dirtyDetailTiles.Add(coordinate);
                    continue;
                }

                _knownDetailTiles.Add(coordinate);
                if (packet is null)
                {
                    if (_detailPackets.Remove(coordinate))
                        removed.Add(coordinate);
                }
                else
                {
                    _detailPackets[coordinate] = packet;
                    updated.Add(packet);
                }

                if (stale)
                    _dirtyDetailTiles.Add(coordinate);
                else
                    _dirtyDetailTiles.Remove(coordinate);
            }
        }

        int targetTileX = GetTargetTile(target.X, _world.OriginMeters.X, _world.WidthCells);
        int targetTileZ = GetTargetTile(target.Z, _world.OriginMeters.Z, _world.DepthCells);

        if (targetTileX != _detailCenterTileX || targetTileZ != _detailCenterTileZ)
        {
            TerrainChunkCoord[] nextCoordinates =
                BuildDetailCoordinates(targetTileX, targetTileZ);
            var nextSet = new HashSet<TerrainChunkCoord>(nextCoordinates);

            // Do not upload packets for tiles that leave the requested window.
            for (int i = updated.Count - 1; i >= 0; i--)
                if (!nextSet.Contains(updated[i].Chunk))
                    updated.RemoveAt(i);

            TerrainDiagnostics.Meshing(
                $"SOURCE_WINDOW_MOVE from=({_detailCenterTileX},{_detailCenterTileZ}) " +
                $"to=({targetTileX},{targetTileZ}) tiles={nextCoordinates.Length} " +
                $"pitch={TerrainGrid.SampleSpacingMeters:0.00}m");

            foreach (TerrainChunkCoord coordinate in _detailCoordinates)
            {
                if (nextSet.Contains(coordinate))
                    continue;

                if (_detailPackets.Remove(coordinate))
                    removed.Add(coordinate);

                _knownDetailTiles.Remove(coordinate);
                _dirtyDetailTiles.Remove(coordinate);
                _tileGenerations.Remove(coordinate);
            }

            _detailCoordinates = nextCoordinates;
            _desiredDetailTiles = nextSet;
            _detailCenterTileX = targetTileX;
            _detailCenterTileZ = targetTileZ;
        }

        ScheduleMissingDetailTiles();
        return new TerrainSurfaceChangeSet(updated.ToArray(), removed.ToArray());
    }

    private void InvalidateVisibleTiles(TerrainSampleBounds changed)
    {
        TerrainSampleBounds bounds = changed.Expand(TerrainGrid.MesherHalo);
        int minTileX = Math.Clamp(bounds.MinX, 0, _world.WidthCells - 1) / TerrainGrid.RenderTileCells;
        int minTileY = Math.Clamp(bounds.MinY, 0, _world.HeightCells - 1) / TerrainGrid.RenderTileCells;
        int minTileZ = Math.Clamp(bounds.MinZ, 0, _world.DepthCells - 1) / TerrainGrid.RenderTileCells;
        int maxTileX = Math.Clamp(bounds.MaxX, 0, _world.WidthCells - 1) / TerrainGrid.RenderTileCells;
        int maxTileY = Math.Clamp(bounds.MaxY, 0, _world.HeightCells - 1) / TerrainGrid.RenderTileCells;
        int maxTileZ = Math.Clamp(bounds.MaxZ, 0, _world.DepthCells - 1) / TerrainGrid.RenderTileCells;

        for (int z = minTileZ; z <= maxTileZ; z++)
        for (int y = minTileY; y <= maxTileY; y++)
        for (int x = minTileX; x <= maxTileX; x++)
        {
            var coordinate = new TerrainChunkCoord(x, y, z);
            if (!_desiredDetailTiles.Contains(coordinate))
                continue;

            _tileGenerations[coordinate] = ++_nextTileGeneration;
            _dirtyDetailTiles.Add(coordinate);
        }
    }

    private long GetTileGeneration(TerrainChunkCoord coordinate) =>
        _tileGenerations.TryGetValue(coordinate, out long generation) ? generation : 0;

    private void ScheduleMissingDetailTiles()
    {
        if (_pendingDetailBuild is not null)
            return;

        var coordinates = new List<TerrainChunkCoord>(MaxTilesPerBuildBatch);
        foreach (TerrainChunkCoord coordinate in _detailCoordinates)
        {
            if (!_knownDetailTiles.Contains(coordinate) ||
                _dirtyDetailTiles.Contains(coordinate))
            {
                coordinates.Add(coordinate);
                if (coordinates.Count == MaxTilesPerBuildBatch)
                    break;
            }
        }

        if (coordinates.Count == 0)
            return;

        var tileCoordinates = coordinates.ToArray();
        var generations = new long[tileCoordinates.Length];
        var snapshots = new TerrainTileSnapshot[tileCoordinates.Length];

        for (int i = 0; i < tileCoordinates.Length; i++)
        {
            TerrainChunkCoord coordinate = tileCoordinates[i];
            if (!_tileGenerations.ContainsKey(coordinate))
                _tileGenerations.Add(coordinate, ++_nextTileGeneration);

            generations[i] = GetTileGeneration(coordinate);
            snapshots[i] = _world.CaptureTile(coordinate);
            _dirtyDetailTiles.Remove(coordinate);
        }

        TerrainDiagnostics.Meshing(
            $"BATCH_START tiles={tileCoordinates.Length} worldVersion={_world.Version} " +
            $"coords={string.Join(",", tileCoordinates.Select((coordinate, index) => $"{coordinate}@{generations[index]}"))}");

        _pendingDetailBuild = BuildDetailBatchAsync(
            tileCoordinates,
            generations,
            snapshots);
    }

    private void RemoveAllDetailTiles(List<TerrainChunkCoord> removed)
    {
        foreach (TerrainChunkCoord coordinate in _detailCoordinates)
        {
            if (_detailPackets.Remove(coordinate))
                removed.Add(coordinate);

            _knownDetailTiles.Remove(coordinate);
            _dirtyDetailTiles.Remove(coordinate);
            _tileGenerations.Remove(coordinate);
        }

        _detailCoordinates = [];
        _desiredDetailTiles.Clear();
        _detailCenterTileX = int.MinValue;
        _detailCenterTileZ = int.MinValue;
    }

    private TerrainChunkCoord[] BuildDetailCoordinates(
        int centerTileX,
        int centerTileZ)
    {
        int tileCountX = (_world.WidthCells + TerrainGrid.RenderTileCells - 1) /
            TerrainGrid.RenderTileCells;
        int tileCountY = (_world.HeightCells + TerrainGrid.RenderTileCells - 1) /
            TerrainGrid.RenderTileCells;
        int tileCountZ = (_world.DepthCells + TerrainGrid.RenderTileCells - 1) /
            TerrainGrid.RenderTileCells;

        int minTileX = Math.Max(0, centerTileX - DetailRadiusTiles);
        int maxTileX = Math.Min(tileCountX - 1, centerTileX + DetailRadiusTiles);
        int minTileZ = Math.Max(0, centerTileZ - DetailRadiusTiles);
        int maxTileZ = Math.Min(tileCountZ - 1, centerTileZ + DetailRadiusTiles);

        var coordinates = new List<TerrainChunkCoord>(
            (maxTileX - minTileX + 1) *
            (maxTileZ - minTileZ + 1) *
            tileCountY);

        // Prioritize the center column around its actual top surface. The full
        // vertical range is still requested; this only changes build order so
        // the visible surface does not wait behind dozens of empty lower tiles.
        int sampleX = Math.Clamp(
            centerTileX * TerrainGrid.RenderTileCells + TerrainGrid.RenderTileCells / 2,
            0, _world.WidthSamples - 1);
        int sampleZ = Math.Clamp(
            centerTileZ * TerrainGrid.RenderTileCells + TerrainGrid.RenderTileCells / 2,
            0, _world.DepthSamples - 1);

        int surfaceSampleY = _world.HeightSamples - 1;
        while (surfaceSampleY > 0 &&
               _world.GetDensity(sampleX, surfaceSampleY, sampleZ) <= 0f)
            surfaceSampleY--;

        int centerTileY = surfaceSampleY / TerrainGrid.RenderTileCells;

        for (int radius = 0; radius <= DetailRadiusTiles; radius++)
        for (int dz = -radius; dz <= radius; dz++)
        for (int dx = -radius; dx <= radius; dx++)
        {
            if (Math.Max(Math.Abs(dx), Math.Abs(dz)) != radius)
                continue;

            int x = centerTileX + dx;
            int z = centerTileZ + dz;
            if (x < minTileX || x > maxTileX ||
                z < minTileZ || z > maxTileZ)
                continue;

            for (int offset = 0; offset < tileCountY; offset++)
            {
                int below = centerTileY - offset;
                if ((uint)below < (uint)tileCountY)
                    coordinates.Add(new TerrainChunkCoord(x, below, z));

                int above = centerTileY + offset;
                if (offset != 0 && (uint)above < (uint)tileCountY)
                    coordinates.Add(new TerrainChunkCoord(x, above, z));
            }
        }

        return coordinates.ToArray();
    }

    private static int GetTargetTile(float worldCoordinate, float worldOrigin, int worldCells)
    {
        float sample = (worldCoordinate - worldOrigin) / TerrainGrid.SampleSpacingMeters;
        int sampleIndex = Math.Clamp(
            float.IsFinite(sample) ? (int)MathF.Floor(sample) : 0,
            0,
            worldCells - 1);

        return sampleIndex / TerrainGrid.RenderTileCells;
    }

    private static Task<TerrainDetailBatch> BuildDetailBatchAsync(
        TerrainChunkCoord[] coordinates,
        long[] generations,
        TerrainTileSnapshot[] snapshots)
    {
        return Task.Run(() =>
        {
            long started = Stopwatch.GetTimestamp();
            var packets = new TerrainSurfacePacket?[coordinates.Length];
            var adaptiveStats = new TerrainHierarchyStatistics[coordinates.Length];
            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1)
            };

            Parallel.For(0, coordinates.Length, options, i =>
            {
                long tileStarted = Stopwatch.GetTimestamp();
                TerrainTileSnapshot snapshot = snapshots[i];
                long sourceVersion = snapshot.Version;
                TerrainSampleBounds coreBounds =
                    TerrainAdaptiveChunkMesher.GetCoreBounds(snapshot, coordinates[i]);
                TerrainSampleBounds sourceBounds =
                    coreBounds.Expand(1 << AdaptiveMinimumLevel);

                TerrainHierarchyBuildResult adaptiveData = TerrainSourceHierarchy.Build(
                    snapshot,
                    sourceBounds,
                    maxNodeCount: 32_768,
                    minimumLevel: AdaptiveMinimumLevel,
                    maximumInterpolationErrorMeters: AdaptiveMaximumErrorMeters,
                    forceFineTileBounds: coreBounds);

                adaptiveStats[i] = adaptiveData.Statistics;
                packets[i] = TerrainAdaptiveChunkMesher.Build(
                    snapshot, adaptiveData, coordinates[i]);

                // Release per-snapshot page references as soon as this tile
                // completes; adaptive leaves own only their compact corner data.
                snapshots[i] = null!;

                TerrainDiagnostics.Meshing(
                    $"TILE_BUILT tile={coordinates[i]} generation={generations[i]} " +
                    $"sourceVersion={sourceVersion} nodes={adaptiveData.Statistics.GeneratedNodes} " +
                    $"leaves={adaptiveData.Statistics.LeafNodes} " +
                    $"surfaceLeaves={adaptiveData.Statistics.SurfaceCandidateLeaves + adaptiveData.Statistics.UncertainLeaves} " +
                    $"storedCorners={adaptiveData.Statistics.StoredCornerValues} " +
                    $"denseEquivalent={adaptiveData.Statistics.DenseEquivalentSamples} " +
                    $"maxError={adaptiveData.Statistics.MaxInterpolationErrorMeters:0.###}m " +
                    $"triangles={packets[i]?.TriangleCount ?? 0} " +
                    $"elapsed={Stopwatch.GetElapsedTime(tileStarted).TotalMilliseconds:0.###}ms");
            });

            long generatedNodes = 0;
            long leafNodes = 0;
            long solidLeaves = 0;
            long airLeaves = 0;
            long surfaceLeaves = 0;
            long storedCorners = 0;
            long denseSamples = 0;
            int fallbackTiles = 0;
            float maxInterpolationError = 0f;

            for (int i = 0; i < adaptiveStats.Length; i++)
            {
                TerrainHierarchyStatistics stats = adaptiveStats[i];
                generatedNodes += stats.GeneratedNodes;
                leafNodes += stats.LeafNodes;
                solidLeaves += stats.ProvenSolidLeaves;
                airLeaves += stats.ProvenAirLeaves;
                surfaceLeaves += stats.SurfaceCandidateLeaves + stats.UncertainLeaves;
                storedCorners += stats.StoredCornerValues;
                denseSamples += stats.DenseEquivalentSamples;
                maxInterpolationError = Math.Max(
                    maxInterpolationError, stats.MaxInterpolationErrorMeters);
                if (stats.BudgetLimitedLeaves > 0)
                    fallbackTiles++;
            }

            var batchStatistics = new TerrainAdaptiveBuildStatistics(
                coordinates.Length,
                generatedNodes,
                leafNodes,
                solidLeaves,
                airLeaves,
                surfaceLeaves,
                storedCorners,
                denseSamples,
                fallbackTiles,
                maxInterpolationError);

            TerrainDiagnostics.Meshing(
                $"BATCH_BUILT tiles={coordinates.Length} triangles={packets.Sum(packet => (long)(packet?.TriangleCount ?? 0))} " +
                $"nodes={batchStatistics.GeneratedNodes} leaves={batchStatistics.LeafNodes} " +
                $"storedCorners={batchStatistics.StoredCornerValues}/{batchStatistics.DenseEquivalentSamples} " +
                $"fallbackTiles={batchStatistics.BudgetFallbackTiles} " +
                $"elapsed={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}ms");
            return new TerrainDetailBatch(coordinates, generations, packets, batchStatistics);
        });
    }

    private sealed record TerrainDetailBatch(
        TerrainChunkCoord[] Coordinates,
        long[] Generations,
        TerrainSurfacePacket?[] Packets,
        TerrainAdaptiveBuildStatistics AdaptiveStatistics);
}
