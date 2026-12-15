using System.Diagnostics;
using System.Numerics;

using RimClone.Engine.Diagnostics;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainWorldScene
{
    // A horizontal tile owns a full-height density column. The window follows
    // camera coverage, never the editor cursor; batches stay bounded.
    private const int MaxTilesPerBuildBatch = 8;
    private const int ViewRadiusQuantizationTiles = 4;
    private const int AdaptiveMinimumLevel = 2;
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
    private int _detailRadiusTiles = int.MinValue;
    private int _nextDetailScheduleIndex;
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

            int tileCountX = (_world.WidthCells + TerrainGrid.RenderTileCells - 1) /
                TerrainGrid.RenderTileCells;
            int tileCountZ = (_world.DepthCells + TerrainGrid.RenderTileCells - 1) /
                TerrainGrid.RenderTileCells;
            int minTileX = Math.Max(0, _detailCenterTileX - _detailRadiusTiles);
            int minTileZ = Math.Max(0, _detailCenterTileZ - _detailRadiusTiles);
            int maxTileX = Math.Min(tileCountX - 1, _detailCenterTileX + _detailRadiusTiles);
            int maxTileZ = Math.Min(tileCountZ - 1, _detailCenterTileZ + _detailRadiusTiles);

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

    public Vector2 DetailYBounds => _detailCoordinates.Length == 0
        ? Vector2.Zero
        : new Vector2(
            _world.OriginMeters.Y,
            _world.OriginMeters.Y + _world.HeightCells * TerrainGrid.SampleSpacingMeters);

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
        Vector3 cameraTarget,
        float cameraDistance,
        float cameraPitch,
        bool forceDetail = false,
        bool editingActive = false)
    {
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

        int targetTileX = GetTargetTile(cameraTarget.X, _world.OriginMeters.X, _world.WidthCells);
        int targetTileZ = GetTargetTile(cameraTarget.Z, _world.OriginMeters.Z, _world.DepthCells);
        int targetRadiusTiles = GetViewRadiusTiles(cameraDistance, cameraPitch);

        if (targetTileX != _detailCenterTileX ||
            targetTileZ != _detailCenterTileZ ||
            targetRadiusTiles != _detailRadiusTiles)
        {
            TerrainChunkCoord[] nextCoordinates =
                BuildDetailCoordinates(targetTileX, targetTileZ, targetRadiusTiles);
            var nextSet = new HashSet<TerrainChunkCoord>(nextCoordinates);

            // Do not upload packets for tiles that leave the requested window.
            for (int i = updated.Count - 1; i >= 0; i--)
                if (!nextSet.Contains(updated[i].Chunk))
                    updated.RemoveAt(i);

            TerrainDiagnostics.Meshing(
                $"CAMERA_WINDOW_MOVE from=({_detailCenterTileX},{_detailCenterTileZ})/{_detailRadiusTiles} " +
                $"to=({targetTileX},{targetTileZ})/{targetRadiusTiles} " +
                $"columns={nextCoordinates.Length} cameraDistance={cameraDistance:0.0}m pitch={cameraPitch:0.00}");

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
            _nextDetailScheduleIndex = 0;
            _detailCenterTileX = targetTileX;
            _detailCenterTileZ = targetTileZ;
            _detailRadiusTiles = targetRadiusTiles;
        }

        ScheduleMissingDetailTiles();
        return new TerrainSurfaceChangeSet(updated.ToArray(), removed.ToArray());
    }

    private void InvalidateVisibleTiles(TerrainSampleBounds changed)
    {
        TerrainSampleBounds bounds = changed.Expand(1 << AdaptiveMinimumLevel);
        int minTileX = Math.Clamp(bounds.MinX, 0, _world.WidthCells - 1) / TerrainGrid.RenderTileCells;
        int minTileZ = Math.Clamp(bounds.MinZ, 0, _world.DepthCells - 1) / TerrainGrid.RenderTileCells;
        int maxTileX = Math.Clamp(bounds.MaxX, 0, _world.WidthCells - 1) / TerrainGrid.RenderTileCells;
        int maxTileZ = Math.Clamp(bounds.MaxZ, 0, _world.DepthCells - 1) / TerrainGrid.RenderTileCells;

        // Each packet owns the complete vertical column, so edits at any Y
        // invalidate the same horizontal tile key.
        for (int z = minTileZ; z <= maxTileZ; z++)
        for (int x = minTileX; x <= maxTileX; x++)
        {
            var coordinate = new TerrainChunkCoord(x, 0, z);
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

        if (_detailCoordinates.Length == 0 ||
            (_knownDetailTiles.Count == _detailCoordinates.Length &&
             _dirtyDetailTiles.Count == 0))
            return;

        var coordinates = new List<TerrainChunkCoord>(MaxTilesPerBuildBatch);
        int scanned = 0;
        while (scanned < _detailCoordinates.Length &&
               coordinates.Count < MaxTilesPerBuildBatch)
        {
            TerrainChunkCoord coordinate = _detailCoordinates[_nextDetailScheduleIndex];
            _nextDetailScheduleIndex++;
            if (_nextDetailScheduleIndex == _detailCoordinates.Length)
                _nextDetailScheduleIndex = 0;
            scanned++;

            if (!_knownDetailTiles.Contains(coordinate) ||
                _dirtyDetailTiles.Contains(coordinate))
                coordinates.Add(coordinate);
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
            snapshots[i] = _world.CaptureColumn(coordinate.X, coordinate.Z);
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
        _nextDetailScheduleIndex = 0;
        _detailCenterTileX = int.MinValue;
        _detailCenterTileZ = int.MinValue;
        _detailRadiusTiles = int.MinValue;
    }

    private int GetViewRadiusTiles(float cameraDistance, float cameraPitch)
    {
        float distance = float.IsFinite(cameraDistance)
            ? Math.Clamp(cameraDistance, 18f, 9_000f)
            : 100f;
        float pitch = float.IsFinite(cameraPitch)
            ? Math.Clamp(cameraPitch, 0.35f, 1.48f)
            : 0.9f;

        // Conservative ground footprint for the renderer's 2.25 focal scale.
        // Quantizing the radius avoids reallocating the tile window on every
        // tiny camera interpolation step.
        float radiusMeters = distance * 0.90f / MathF.Max(0.35f, MathF.Sin(pitch));
        int rawRadius = (int)MathF.Ceiling(
            radiusMeters / (TerrainGrid.RenderTileCells * TerrainGrid.SampleSpacingMeters));
        int quantized = ((Math.Max(2, rawRadius) + ViewRadiusQuantizationTiles - 1) /
            ViewRadiusQuantizationTiles) * ViewRadiusQuantizationTiles;
        int maximumRadius = Math.Max(
            (_world.WidthCells + TerrainGrid.RenderTileCells - 1) / TerrainGrid.RenderTileCells,
            (_world.DepthCells + TerrainGrid.RenderTileCells - 1) / TerrainGrid.RenderTileCells);

        return Math.Min(quantized, maximumRadius);
    }

    private TerrainChunkCoord[] BuildDetailCoordinates(
        int centerTileX,
        int centerTileZ,
        int radiusTiles)
    {
        int tileCountX = (_world.WidthCells + TerrainGrid.RenderTileCells - 1) /
            TerrainGrid.RenderTileCells;
        int tileCountZ = (_world.DepthCells + TerrainGrid.RenderTileCells - 1) /
            TerrainGrid.RenderTileCells;

        int minTileX = Math.Max(0, centerTileX - radiusTiles);
        int maxTileX = Math.Min(tileCountX - 1, centerTileX + radiusTiles);
        int minTileZ = Math.Max(0, centerTileZ - radiusTiles);
        int maxTileZ = Math.Min(tileCountZ - 1, centerTileZ + radiusTiles);

        var coordinates = new List<TerrainChunkCoord>(
            (maxTileX - minTileX + 1) * (maxTileZ - minTileZ + 1));

        // Center-first square rings keep the nearest screen tiles first in the
        // bounded worker queue. Every horizontal tile owns its full Y column.
        for (int ring = 0; ring <= radiusTiles; ring++)
        for (int dz = -ring; dz <= ring; dz++)
        for (int dx = -ring; dx <= ring; dx++)
        {
            if (Math.Max(Math.Abs(dx), Math.Abs(dz)) != ring)
                continue;

            int x = centerTileX + dx;
            int z = centerTileZ + dz;
            if ((uint)x >= (uint)tileCountX || (uint)z >= (uint)tileCountZ)
                continue;

            coordinates.Add(new TerrainChunkCoord(x, 0, z));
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
                    TerrainAdaptiveChunkMesher.GetColumnCoreBounds(snapshot, coordinates[i]);
                TerrainSampleBounds sourceBounds =
                    coreBounds.Expand(1 << AdaptiveMinimumLevel);

                TerrainHierarchyBuildResult adaptiveData = TerrainSourceHierarchy.Build(
                    snapshot,
                    sourceBounds,
                    maxNodeCount: 65_536,
                    minimumLevel: AdaptiveMinimumLevel,
                    maximumInterpolationErrorMeters: AdaptiveMaximumErrorMeters);

                adaptiveStats[i] = adaptiveData.Statistics;
                packets[i] = TerrainAdaptiveChunkMesher.Build(
                    snapshot, adaptiveData, coordinates[i], coreBounds);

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
