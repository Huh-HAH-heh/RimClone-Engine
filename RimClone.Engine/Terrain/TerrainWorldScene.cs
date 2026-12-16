using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;

using RimClone.Engine.Diagnostics;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainWorldScene
{
    // Each small batch can publish finished tiles while subsequent batches are pending.
    private const int MaxConcurrentTileBuilds = 7;
    private const int MaxTilesPerBuildBatch = 16;
    private const int MaxPublishedTilesPerFrame = 8;
    private const int MaxSnapshotsPerFrame = 512;
    private const double SnapshotCaptureBudgetMs = 1.5d;
    private const int ViewRadiusQuantizationTiles = 4;
    private const int VerticalSelectionCacheCapacity = 65_536;
    private const int AdaptiveMinimumLevel = TerrainGrid.AdaptiveMinimumLevel;
    private const float AdaptiveMaximumErrorMeters = 0.35f;

    private readonly TerrainWorldData _world;
    private readonly Dictionary<TerrainChunkCoord, TerrainSurfacePacket> _detailPackets = new();
    private readonly HashSet<TerrainChunkCoord> _knownDetailTiles = new();
    private readonly HashSet<TerrainChunkCoord> _dirtyDetailTiles = new();
    private readonly Dictionary<TerrainChunkCoord, long> _tileGenerations = new();
    private readonly Dictionary<TerrainChunkColumnCoord, TerrainVerticalTileSelection> _verticalSelectionCache = new();
    private readonly Queue<TerrainChunkColumnCoord> _verticalSelectionCacheOrder = new();
    private readonly List<TerrainEditMarker> _recentEditMarkers = new(12);
    private TerrainSurfacePacket? _editMarkerPacket;
    private long _editMarkerRevision;

    private TerrainChunkCoord[] _detailCoordinates = [];
    private HashSet<TerrainChunkCoord> _desiredDetailTiles = [];
    private TerrainCaptureBatch? _pendingCaptureBatch;
    private Task<TerrainAdaptiveBuildStatistics>? _pendingDetailBuild;
    private readonly ConcurrentQueue<TerrainTileBuildResult> _completedDetailTiles = new();
    private TerrainSourceHierarchy.SharedNodeCache? _sharedNodeCache;
    private int _nextDetailCoordinateIndex;
    private int _detailCenterTileX = int.MinValue;
    private int _detailCenterTileZ = int.MinValue;
    private int _detailRadiusTiles = int.MinValue;
    private int _detailYawBucket = int.MinValue;
    private int _detailPitchBucket = int.MinValue;
    private int _detailAspectBucket = int.MinValue;
    private int _detailDistanceBucket = int.MinValue;
    private int _detailTargetXBucket = int.MinValue;
    private int _detailTargetYBucket = int.MinValue;
    private int _detailTargetZBucket = int.MinValue;
    private long _nextTileGeneration;
    private TerrainAdaptiveBuildStatistics _lastAdaptiveStatistics;

    public TerrainStorageStatistics StorageStatistics => _world.GetStorageStatistics();
    public TerrainAdaptiveBuildStatistics AdaptiveStatistics => _lastAdaptiveStatistics;
    public TerrainBaseDensityCacheStatistics BaseDensityCacheStatistics => _world.BaseDensityCacheStatistics;
    internal TerrainWorldData WorldForRaycast => _world;
    public bool UseDetailedSurface => true;
    public bool IsBuildingDetail =>
        _pendingCaptureBatch is not null ||
        _pendingDetailBuild is not null ||
        !_completedDetailTiles.IsEmpty ||
        _nextDetailCoordinateIndex < _detailCoordinates.Length ||
        _dirtyDetailTiles.Count > 0;
    public bool IsCapturingDetail => _pendingCaptureBatch is not null;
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
        _sharedNodeCache = null;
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
        float cameraYaw = 0f,
        float aspectRatio = 16f / 9f,
        bool forceDetail = false,
        bool editingActive = false)
    {
        _ = forceDetail;
        _ = editingActive;

        var updated = new List<TerrainSurfacePacket>();
        var removed = new List<TerrainChunkCoord>();

        if (_pendingDetailBuild is { IsCompleted: true } completedBuild)
        {
            TerrainAdaptiveBuildStatistics batchStatistics = completedBuild.GetAwaiter().GetResult();
            _pendingDetailBuild = null;
            _lastAdaptiveStatistics = AccumulateStatistics(_lastAdaptiveStatistics, batchStatistics);
        }

        DrainCompletedDetailTiles(updated, removed);

        float safeAspect = float.IsFinite(aspectRatio)
            ? Math.Clamp(aspectRatio, 0.5f, 4f)
            : 16f / 9f;
        int targetTileX = GetTargetTile(cameraTarget.X, _world.OriginMeters.X, _world.WidthCells);
        int targetTileZ = GetTargetTile(cameraTarget.Z, _world.OriginMeters.Z, _world.DepthCells);
        int targetRadiusTiles = GetViewRadiusTiles(cameraDistance, cameraPitch, safeAspect);

        const float CameraBucketRadians = MathF.PI / 60f;
        float tileMeters = TerrainGrid.RenderTileCells * TerrainGrid.SampleSpacingMeters;
        float targetBucketMeters = tileMeters * 0.5f;
        int yawBucket = (int)MathF.Round(cameraYaw / CameraBucketRadians);
        int pitchBucket = (int)MathF.Round(cameraPitch / CameraBucketRadians);
        int aspectBucket = (int)MathF.Round(safeAspect * 20f);
        int distanceBucket = (int)MathF.Round(cameraDistance / targetBucketMeters);
        int targetXBucket = (int)MathF.Floor((cameraTarget.X - _world.OriginMeters.X) / targetBucketMeters);
        int targetYBucket = (int)MathF.Floor((cameraTarget.Y - _world.OriginMeters.Y) / targetBucketMeters);
        int targetZBucket = (int)MathF.Floor((cameraTarget.Z - _world.OriginMeters.Z) / targetBucketMeters);

        bool viewChanged =
            targetTileX != _detailCenterTileX ||
            targetTileZ != _detailCenterTileZ ||
            targetRadiusTiles != _detailRadiusTiles ||
            yawBucket != _detailYawBucket ||
            pitchBucket != _detailPitchBucket ||
            aspectBucket != _detailAspectBucket ||
            distanceBucket != _detailDistanceBucket ||
            targetXBucket != _detailTargetXBucket ||
            targetYBucket != _detailTargetYBucket ||
            targetZBucket != _detailTargetZBucket;

        if (viewChanged)
        {
            TerrainChunkCoord[] nextCoordinates = BuildDetailCoordinates(
                cameraTarget, cameraYaw, cameraPitch, cameraDistance, safeAspect,
                targetTileX, targetTileZ, targetRadiusTiles);
            var nextSet = new HashSet<TerrainChunkCoord>(nextCoordinates);

            for (int i = updated.Count - 1; i >= 0; i--)
                if (!nextSet.Contains(updated[i].Chunk))
                    updated.RemoveAt(i);

            TerrainDiagnostics.Meshing(
                $"CAMERA_WINDOW_MOVE from=({_detailCenterTileX},{_detailCenterTileZ})/{_detailRadiusTiles} " +
                $"to=({targetTileX},{targetTileZ})/{targetRadiusTiles} " +
                $"tiles={nextCoordinates.Length} yaw={cameraYaw:0.00} pitch={cameraPitch:0.00} " +
                $"distance={cameraDistance:0.0}m aspect={safeAspect:0.###}");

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

            _pendingCaptureBatch = null;
            _nextDetailCoordinateIndex = 0;
            bool spatialWindowChanged =
                targetTileX != _detailCenterTileX ||
                targetTileZ != _detailCenterTileZ ||
                targetRadiusTiles != _detailRadiusTiles;
            if (spatialWindowChanged || _sharedNodeCache is null)
                _sharedNodeCache = new TerrainSourceHierarchy.SharedNodeCache();
            _lastAdaptiveStatistics = default;
            _detailCoordinates = nextCoordinates;
            _desiredDetailTiles = nextSet;
            _detailCenterTileX = targetTileX;
            _detailCenterTileZ = targetTileZ;
            _detailRadiusTiles = targetRadiusTiles;
            _detailYawBucket = yawBucket;
            _detailPitchBucket = pitchBucket;
            _detailAspectBucket = aspectBucket;
            _detailDistanceBucket = distanceBucket;
            _detailTargetXBucket = targetXBucket;
            _detailTargetYBucket = targetYBucket;
            _detailTargetZBucket = targetZBucket;
        }

        ScheduleMissingDetailTiles();
        return new TerrainSurfaceChangeSet(updated.ToArray(), removed.ToArray());
    }

    private void DrainCompletedDetailTiles(
        List<TerrainSurfacePacket> updated,
        List<TerrainChunkCoord> removed)
    {
        int published = 0;
        int packets = 0;
        int stale = 0;
        int dequeued = 0;

        while (dequeued < MaxPublishedTilesPerFrame &&
               _completedDetailTiles.TryDequeue(out TerrainTileBuildResult result))
        {
            dequeued++;
            if (!_desiredDetailTiles.Contains(result.Coordinate))
                continue;

            bool isStale =
                result.Generation != GetTileGeneration(result.Coordinate) ||
                result.SourceVersion != _world.Version;
            if (isStale)
            {
                stale++;
                _dirtyDetailTiles.Add(result.Coordinate);
                if (!_detailPackets.ContainsKey(result.Coordinate))
                    _knownDetailTiles.Remove(result.Coordinate);
                _nextDetailCoordinateIndex = 0;
                continue;
            }

            published++;
            _knownDetailTiles.Add(result.Coordinate);
            _dirtyDetailTiles.Remove(result.Coordinate);

            if (result.Packet is null)
            {
                if (_detailPackets.Remove(result.Coordinate))
                    removed.Add(result.Coordinate);
                continue;
            }

            bool geometryChanged =
                !_detailPackets.TryGetValue(result.Coordinate, out TerrainSurfacePacket? previous) ||
                previous.GeometryHash != result.Packet.GeometryHash;
            _detailPackets[result.Coordinate] = result.Packet;
            if (geometryChanged)
            {
                packets++;
                updated.Add(result.Packet);
            }
        }

        if (published > 0 || stale > 0)
        {
            TerrainDiagnostics.Meshing(
                $"WORLD_TILE_PUBLISH dequeued={dequeued} completed={published} " +
                $"packets={packets} stale={stale} resident={_detailPackets.Count} " +
                $"known={_knownDetailTiles.Count}/{_detailCoordinates.Length}");
        }
    }

    private static TerrainAdaptiveBuildStatistics AccumulateStatistics(
        in TerrainAdaptiveBuildStatistics total,
        in TerrainAdaptiveBuildStatistics batch) =>
        new(
            total.Tiles + batch.Tiles,
            total.GeneratedNodes + batch.GeneratedNodes,
            total.LeafNodes + batch.LeafNodes,
            total.ProvenSolidLeaves + batch.ProvenSolidLeaves,
            total.ProvenAirLeaves + batch.ProvenAirLeaves,
            total.SurfaceLeaves + batch.SurfaceLeaves,
            total.StoredCornerValues + batch.StoredCornerValues,
            total.DenseEquivalentSamples + batch.DenseEquivalentSamples,
            total.BudgetFallbackTiles + batch.BudgetFallbackTiles,
            Math.Max(total.MaxInterpolationErrorMeters, batch.MaxInterpolationErrorMeters));

    private void InvalidateVisibleTiles(TerrainSampleBounds changed)
    {
        TerrainSampleBounds bounds = changed.Expand(
            Math.Max(TerrainGrid.AdaptiveHierarchyHaloSamples, TerrainGrid.MesherHalo));
        int minTileX = Math.Clamp(bounds.MinX, 0, _world.WidthCells - 1) / TerrainGrid.RenderTileCells;
        int minTileZ = Math.Clamp(bounds.MinZ, 0, _world.DepthCells - 1) / TerrainGrid.RenderTileCells;
        int maxTileX = Math.Clamp(bounds.MaxX, 0, _world.WidthCells - 1) / TerrainGrid.RenderTileCells;
        int maxTileZ = Math.Clamp(bounds.MaxZ, 0, _world.DepthCells - 1) / TerrainGrid.RenderTileCells;

        int minTileY = Math.Clamp(bounds.MinY, 0, _world.HeightCells - 1) /
            TerrainGrid.RenderTileCells;
        int maxTileY = Math.Clamp(bounds.MaxY, 0, _world.HeightCells - 1) /
            TerrainGrid.RenderTileCells;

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

        if (_dirtyDetailTiles.Count > 0)
        {
            _nextDetailCoordinateIndex = 0;
            _sharedNodeCache = null;
        }
    }

    private long GetTileGeneration(TerrainChunkCoord coordinate) =>
        _tileGenerations.TryGetValue(coordinate, out long generation) ? generation : 0;

    private void ScheduleMissingDetailTiles()
    {
        if (_pendingDetailBuild is not null ||
            !_completedDetailTiles.IsEmpty ||
            _detailCoordinates.Length == 0)
            return;

        if (_pendingCaptureBatch is null)
        {
            var coordinates = new List<TerrainChunkCoord>(MaxTilesPerBuildBatch);
            var generations = new List<long>(MaxTilesPerBuildBatch);
            int startIndex = _nextDetailCoordinateIndex;

            while (_nextDetailCoordinateIndex < _detailCoordinates.Length &&
                   coordinates.Count < MaxTilesPerBuildBatch)
            {
                TerrainChunkCoord coordinate = _detailCoordinates[_nextDetailCoordinateIndex++];
                if (_knownDetailTiles.Contains(coordinate) &&
                    !_dirtyDetailTiles.Contains(coordinate))
                    continue;

                if (!_tileGenerations.TryGetValue(coordinate, out long generation))
                {
                    generation = ++_nextTileGeneration;
                    _tileGenerations.Add(coordinate, generation);
                }

                coordinates.Add(coordinate);
                generations.Add(generation);
            }

            if (coordinates.Count == 0)
                return;

            TerrainChunkCoord[] tileCoordinates = coordinates.ToArray();
            long[] tileGenerations = generations.ToArray();
            TerrainBaseDensityCacheStatistics cacheBefore = _world.BaseDensityCacheStatistics;
            _pendingCaptureBatch = new TerrainCaptureBatch(
                tileCoordinates,
                tileGenerations,
                new TerrainTileSnapshot[tileCoordinates.Length],
                new double[tileCoordinates.Length],
                cacheBefore,
                _world.Version,
                startIndex);

            TerrainDiagnostics.Meshing(
                $"WORLD_BATCH_CAPTURE_START tiles={tileCoordinates.Length} " +
                $"windowIndex={startIndex}-{_nextDetailCoordinateIndex}/{_detailCoordinates.Length} " +
                $"version={_world.Version}");
        }

        TerrainCaptureBatch batch = _pendingCaptureBatch;
        if (batch.WorldVersion != _world.Version)
        {
            TerrainDiagnostics.Meshing(
                $"WORLD_BATCH_CAPTURE_RESTART reason=world-version " +
                $"captured={batch.NextIndex}/{batch.Coordinates.Length} " +
                $"snapshotVersion={batch.WorldVersion} currentVersion={_world.Version}");
            _nextDetailCoordinateIndex = Math.Min(
                _nextDetailCoordinateIndex, batch.StartCoordinateIndex);
            _pendingCaptureBatch = null;
            _sharedNodeCache = null;
            return;
        }

        long frameStarted = Stopwatch.GetTimestamp();
        int capturedThisFrame = 0;
        while (batch.NextIndex < batch.Coordinates.Length &&
               capturedThisFrame < MaxSnapshotsPerFrame)
        {
            int index = batch.NextIndex;
            long captureStarted = Stopwatch.GetTimestamp();
            batch.Snapshots[index] = _world.CaptureTile(batch.Coordinates[index]);
            double elapsedMs = Stopwatch.GetElapsedTime(captureStarted).TotalMilliseconds;
            batch.CaptureTimesMs[index] = elapsedMs;
            batch.CaptureWorkMs += elapsedMs;
            batch.NextIndex++;
            capturedThisFrame++;

            if ((capturedThisFrame & 7) == 0 &&
                Stopwatch.GetElapsedTime(frameStarted).TotalMilliseconds >= SnapshotCaptureBudgetMs)
                break;
        }

        batch.CaptureFrames++;
        if (batch.NextIndex < batch.Coordinates.Length)
            return;

        _pendingCaptureBatch = null;
        double captureSpanMs = Stopwatch.GetElapsedTime(batch.StartedAt).TotalMilliseconds;

        TerrainDiagnostics.Meshing(
            $"WORLD_BATCH_CAPTURE_READY tiles={batch.Coordinates.Length} " +
            $"frames={batch.CaptureFrames} work={batch.CaptureWorkMs:0.###}ms " +
            $"span={captureSpanMs:0.###}ms");

        TerrainSourceHierarchy.SharedNodeCache sharedNodeCache =
            _sharedNodeCache ??= new TerrainSourceHierarchy.SharedNodeCache();

        TerrainDiagnostics.Meshing(
            $"WORLD_BATCH_BUILD_START tiles={batch.Coordinates.Length} " +
            $"windowIndex={batch.StartCoordinateIndex}-{_nextDetailCoordinateIndex}/{_detailCoordinates.Length} " +
            $"workers={Math.Clamp(Environment.ProcessorCount - 1, 1, MaxConcurrentTileBuilds)} " +
            $"worldVersion={batch.WorldVersion} " +
            $"firstTiles={string.Join(",", batch.Coordinates.Take(8))}");

        _pendingDetailBuild = BuildDetailBatchAsync(
            batch.Coordinates,
            batch.Generations,
            batch.Snapshots,
            batch.CaptureTimesMs,
            _world,
            batch.CacheBefore,
            sharedNodeCache,
            _completedDetailTiles);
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

        _pendingCaptureBatch = null;
        _nextDetailCoordinateIndex = 0;
        _sharedNodeCache = null;
        _detailCoordinates = [];
        _desiredDetailTiles.Clear();
        _detailCenterTileX = int.MinValue;
        _detailCenterTileZ = int.MinValue;
        _detailRadiusTiles = int.MinValue;
    }

    private int GetViewRadiusTiles(
        float cameraDistance, float cameraPitch, float aspectRatio)
    {
        float distance = float.IsFinite(cameraDistance)
            ? Math.Clamp(cameraDistance, 18f, 9_000f)
            : 100f;
        float pitch = float.IsFinite(cameraPitch)
            ? Math.Clamp(cameraPitch, 0.35f, 1.48f)
            : 0.9f;
        float aspect = float.IsFinite(aspectRatio)
            ? Math.Clamp(aspectRatio, 0.5f, 4f)
            : 16f / 9f;

        float horizontalExpansion = Math.Max(1f, aspect / (16f / 9f));
        float radiusMeters = distance * 0.90f * horizontalExpansion /
            MathF.Max(0.35f, MathF.Sin(pitch));
        int rawRadius = (int)MathF.Ceiling(
            radiusMeters /
            (TerrainGrid.RenderTileCells * TerrainGrid.SampleSpacingMeters));
        int quantized = ((Math.Max(2, rawRadius) + ViewRadiusQuantizationTiles - 1) /
            ViewRadiusQuantizationTiles) * ViewRadiusQuantizationTiles;
        int maximumRadius = Math.Max(
            (_world.WidthCells + TerrainGrid.RenderTileCells - 1) / TerrainGrid.RenderTileCells,
            (_world.DepthCells + TerrainGrid.RenderTileCells - 1) / TerrainGrid.RenderTileCells);

        return Math.Min(quantized, maximumRadius);
    }

    private TerrainChunkCoord[] BuildDetailCoordinates(
        Vector3 cameraTarget,
        float cameraYaw,
        float cameraPitch,
        float cameraDistance,
        float aspectRatio,
        int centerTileX,
        int centerTileZ,
        int radiusTiles)
    {
        int tileCountX = (_world.WidthCells + TerrainGrid.RenderTileCells - 1) /
            TerrainGrid.RenderTileCells;
        int tileCountY = (_world.HeightCells + TerrainGrid.RenderTileCells - 1) /
            TerrainGrid.RenderTileCells;
        int tileCountZ = (_world.DepthCells + TerrainGrid.RenderTileCells - 1) /
            TerrainGrid.RenderTileCells;

        int minTileX = Math.Max(0, centerTileX - radiusTiles);
        int maxTileX = Math.Min(tileCountX - 1, centerTileX + radiusTiles);
        int minTileZ = Math.Max(0, centerTileZ - radiusTiles);
        int maxTileZ = Math.Min(tileCountZ - 1, centerTileZ + radiusTiles);
        int horizontalColumnCapacity = checked(
            (maxTileX - minTileX + 1) * (maxTileZ - minTileZ + 1));

        var priorities = new List<TerrainTilePriority>(horizontalColumnCapacity * 3);
        int selectedColumns = 0;
        int frustumRejected = 0;
        float spacing = TerrainGrid.SampleSpacingMeters;
        int haloSamples = Math.Max(TerrainGrid.AdaptiveHierarchyHaloSamples, TerrainGrid.MesherHalo);
        Vector3 cameraPosition = GetCameraPosition(
            cameraTarget, cameraYaw, cameraPitch, cameraDistance);

        // Frustum visibility is evaluated once per column. Final ordering is
        // distance-based, so repeatedly walking the same square rings is wasted work.
        for (int z = minTileZ; z <= maxTileZ; z++)
        for (int x = minTileX; x <= maxTileX; x++)
        {

            TerrainVerticalTileSelection selection = GetCachedVerticalTileSelection(x, z, tileCountY);
            ulong mask = selection.TileMask | _world.GetEditedVerticalTileMask(x, z);
            if (mask == 0UL)
                continue;

            selectedColumns++;
            int minSampleX = Math.Max(0, x * TerrainGrid.RenderTileCells - haloSamples);
            int maxSampleX = Math.Min(
                _world.WidthSamples - 1,
                (x + 1) * TerrainGrid.RenderTileCells + haloSamples);
            int minSampleZ = Math.Max(0, z * TerrainGrid.RenderTileCells - haloSamples);
            int maxSampleZ = Math.Min(
                _world.DepthSamples - 1,
                (z + 1) * TerrainGrid.RenderTileCells + haloSamples);

            if (tileCountY <= 64)
            {
                // Visit only vertical layers present in the column mask.
                // This avoids a full Y scan before distance sorting.
                mask &= TerrainVerticalTileMask.Full(tileCountY);
                while (mask != 0UL)
                {
                    int y = BitOperations.TrailingZeroCount(mask);
                    mask &= mask - 1UL;

                    if (!TryAddTilePriority(
                            _world, priorities, x, y, z,
                            minSampleX, maxSampleX, minSampleZ, maxSampleZ,
                            cameraPosition, cameraTarget,
                            cameraYaw, cameraPitch, cameraDistance, aspectRatio,
                            spacing, haloSamples))
                        frustumRejected++;
                }
            }
            else
            {
                // The 64-bit mask cannot represent taller worlds.
                for (int y = 0; y < tileCountY; y++)
                {
                    if (!TryAddTilePriority(
                            _world, priorities, x, y, z,
                            minSampleX, maxSampleX, minSampleZ, maxSampleZ,
                            cameraPosition, cameraTarget,
                            cameraYaw, cameraPitch, cameraDistance, aspectRatio,
                            spacing, haloSamples))
                        frustumRejected++;
                }
            }
        }

        priorities.Sort(static (a, b) =>
        {
            // Frustum is a scheduling hint, never a visibility gate.
            // Keep the full camera-centered prefetch window resident so turns,
            // high pitch and camera movement do not expose empty terrain.
            int comparison = b.FrustumVisible.CompareTo(a.FrustumVisible);
            if (comparison != 0)
                return comparison;

            comparison = a.DistanceSquared.CompareTo(b.DistanceSquared);
            if (comparison != 0)
                return comparison;

            comparison = a.Coordinate.X.CompareTo(b.Coordinate.X);
            if (comparison != 0)
                return comparison;
            comparison = a.Coordinate.Y.CompareTo(b.Coordinate.Y);
            return comparison != 0
                ? comparison
                : a.Coordinate.Z.CompareTo(b.Coordinate.Z);
        });

        var coordinates = new TerrainChunkCoord[priorities.Count];
        for (int i = 0; i < priorities.Count; i++)
            coordinates[i] = priorities[i].Coordinate;

        TerrainDiagnostics.Meshing(
            $"VERTICAL_SELECTION columns={selectedColumns} candidates={priorities.Count} " +
            $"frustumPreferred={priorities.Count - frustumRejected} prefetchOutsideFrustum={frustumRejected} " +
            $"windowColumns={horizontalColumnCapacity} " +
            $"maskCache={_verticalSelectionCache.Count}/{VerticalSelectionCacheCapacity} " +
            $"priority=frustum-then-distance-prefetch-included");

        return coordinates;
    }

    internal static bool TryAddTilePriority(
        TerrainWorldData world,
        List<TerrainTilePriority> priorities,
        int tileX,
        int tileY,
        int tileZ,
        int minSampleX,
        int maxSampleX,
        int minSampleZ,
        int maxSampleZ,
        Vector3 cameraPosition,
        Vector3 cameraTarget,
        float cameraYaw,
        float cameraPitch,
        float cameraDistance,
        float aspectRatio,
        float spacing,
        int haloSamples)
    {
        int minSampleY = Math.Max(0, tileY * TerrainGrid.RenderTileCells - haloSamples);
        int maxSampleY = Math.Min(
            world.HeightSamples - 1,
            (tileY + 1) * TerrainGrid.RenderTileCells + haloSamples);
        Vector3 boundsMin = world.OriginMeters + new Vector3(
            minSampleX * spacing, minSampleY * spacing, minSampleZ * spacing);
        Vector3 boundsMax = world.OriginMeters + new Vector3(
            maxSampleX * spacing, maxSampleY * spacing, maxSampleZ * spacing);

        bool frustumVisible = IntersectsCameraFrustum(
            boundsMin, boundsMax, cameraTarget,
            cameraYaw, cameraPitch, cameraDistance, aspectRatio);

        Vector3 tileCenter = (boundsMin + boundsMax) * 0.5f;
        priorities.Add(new TerrainTilePriority(
            frustumVisible,
            Vector3.DistanceSquared(cameraPosition, tileCenter),
            new TerrainChunkCoord(tileX, tileY, tileZ)));

        // False means "prefetch after visible tiles", not "discard this tile".
        return frustumVisible;
    }

    internal static Vector3 GetCameraPosition(
        Vector3 cameraTarget,
        float yaw,
        float pitch,
        float cameraDistance)
    {
        float sinYaw = MathF.Sin(yaw);
        float cosYaw = MathF.Cos(yaw);
        float sinPitch = MathF.Sin(pitch);
        float cosPitch = MathF.Cos(pitch);

        return cameraTarget + new Vector3(
            -sinYaw * cosPitch,
            sinPitch,
            cosYaw * cosPitch) * cameraDistance;
    }

    internal static bool IntersectsCameraFrustum(
        Vector3 boundsMin,
        Vector3 boundsMax,
        Vector3 cameraTarget,
        float yaw,
        float pitch,
        float cameraDistance,
        float aspectRatio)
    {
        if (!float.IsFinite(cameraDistance) || cameraDistance <= 0f ||
            !float.IsFinite(yaw) || !float.IsFinite(pitch) ||
            !float.IsFinite(aspectRatio) || aspectRatio <= 0f)
            return false;

        Vector3 center = (boundsMin + boundsMax) * 0.5f - cameraTarget;
        Vector3 extent = (boundsMax - boundsMin) * 0.5f;

        float sinYaw = MathF.Sin(yaw);
        float cosYaw = MathF.Cos(yaw);
        float sinPitch = MathF.Sin(pitch);
        float cosPitch = MathF.Cos(pitch);
        // Points from the camera toward the target.
        Vector3 depthNormal = new(
            sinYaw * cosPitch,
            -sinPitch,
            -cosYaw * cosPitch);

        const float FocalLength = 2.25f;
        const float FrustumPadding = 0.06f;
        float horizontalSlope = aspectRatio / FocalLength + FrustumPadding;
        float verticalSlope = 1f / FocalLength + FrustumPadding;

        if (OutsidePlane(depthNormal, cameraDistance - 0.1f, center, extent))
            return false;
        if (OutsidePlane(-depthNormal, 12_000f - cameraDistance, center, extent))
            return false;

        Vector3 viewX = new(cosYaw, 0f, sinYaw);
        // Camera-up in world space; positive world Y is up.
        Vector3 viewY = new(
            sinYaw * sinPitch,
            cosPitch,
            -cosYaw * sinPitch);

        Vector3 leftNormal = viewX + depthNormal * horizontalSlope;
        Vector3 rightNormal = -viewX + depthNormal * horizontalSlope;
        Vector3 bottomNormal = viewY + depthNormal * verticalSlope;
        Vector3 topNormal = -viewY + depthNormal * verticalSlope;

        return !OutsidePlane(leftNormal, horizontalSlope * cameraDistance, center, extent) &&
               !OutsidePlane(rightNormal, horizontalSlope * cameraDistance, center, extent) &&
               !OutsidePlane(bottomNormal, verticalSlope * cameraDistance, center, extent) &&
               !OutsidePlane(topNormal, verticalSlope * cameraDistance, center, extent);
    }

    private static bool OutsidePlane(
        Vector3 normal,
        float constant,
        Vector3 center,
        Vector3 extent)
    {
        float maximum =
            Vector3.Dot(normal, center) + constant +
            MathF.Abs(normal.X) * extent.X +
            MathF.Abs(normal.Y) * extent.Y +
            MathF.Abs(normal.Z) * extent.Z;
        return maximum < 0f;
    }

    private TerrainVerticalTileSelection GetCachedVerticalTileSelection(
        int tileX,
        int tileZ,
        int tileCountY)
    {
        TerrainChunkColumnCoord key = new(tileX, tileZ);
        if (_verticalSelectionCache.TryGetValue(
                key, out TerrainVerticalTileSelection cached))
            return cached;

        TerrainVerticalTileSelection selection =
            _world.GetProceduralVerticalTileSelection(tileX, tileZ, tileCountY);

        if (_verticalSelectionCache.Count >= VerticalSelectionCacheCapacity &&
            _verticalSelectionCacheOrder.TryDequeue(out TerrainChunkColumnCoord oldest))
            _verticalSelectionCache.Remove(oldest);

        _verticalSelectionCache.Add(key, selection);
        _verticalSelectionCacheOrder.Enqueue(key);
        return selection;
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

    private static Task<TerrainAdaptiveBuildStatistics> BuildDetailBatchAsync(
        TerrainChunkCoord[] coordinates,
        long[] generations,
        TerrainTileSnapshot[] snapshots,
        double[] captureTimesMs,
        TerrainWorldData world,
        TerrainBaseDensityCacheStatistics cacheBefore,
        TerrainSourceHierarchy.SharedNodeCache sharedNodeCache,
        ConcurrentQueue<TerrainTileBuildResult> completedTiles)
    {
        return Task.Run(() =>
        {
            long started = Stopwatch.GetTimestamp();
            var adaptiveStats = new TerrainHierarchyStatistics[coordinates.Length];
            var hierarchyTimesMs = new double[coordinates.Length];
            var meshTimesMs = new double[coordinates.Length];
            var triangleCounts = new int[coordinates.Length];
            int workerCount = Math.Clamp(
                Environment.ProcessorCount - 1, 1, MaxConcurrentTileBuilds);
            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = workerCount
            };

            Parallel.For(0, coordinates.Length, options, i =>
            {
                TerrainTileSnapshot snapshot = snapshots[i];
                long sourceVersion = snapshot.Version;
                TerrainSampleBounds coreBounds =
                    TerrainAdaptiveChunkMesher.GetCoreBounds(snapshot, coordinates[i]);
                TerrainSampleBounds sourceBounds =
                    coreBounds.Expand(TerrainGrid.AdaptiveHierarchyHaloSamples);

                long hierarchyStarted = Stopwatch.GetTimestamp();
                TerrainHierarchyBuildResult adaptiveData = TerrainSourceHierarchy.Build(
                    snapshot,
                    sourceBounds,
                    maxNodeCount: 32_768,
                    minimumLevel: AdaptiveMinimumLevel,
                    maximumInterpolationErrorMeters: AdaptiveMaximumErrorMeters,
                    forceFineTileBounds: coreBounds,
                    sharedNodeCache: sharedNodeCache);
                hierarchyTimesMs[i] =
                    Stopwatch.GetElapsedTime(hierarchyStarted).TotalMilliseconds;

                long meshStarted = Stopwatch.GetTimestamp();
                TerrainSurfacePacket? packet = TerrainAdaptiveChunkMesher.Build(
                    snapshot, adaptiveData, coordinates[i]);
                meshTimesMs[i] =
                    Stopwatch.GetElapsedTime(meshStarted).TotalMilliseconds;
                adaptiveStats[i] = adaptiveData.Statistics;
                triangleCounts[i] = packet?.TriangleCount ?? 0;

                // Publish every result as soon as this worker finishes. A null
                // packet is still a completed (empty) tile and must be published.
                completedTiles.Enqueue(new TerrainTileBuildResult(
                    coordinates[i], generations[i], sourceVersion, packet));

                if (hierarchyTimesMs[i] >= 3d ||
                    meshTimesMs[i] >= 1d ||
                    adaptiveData.Statistics.BudgetLimitedLeaves > 0)
                {
                    TerrainDiagnostics.Meshing(
                        $"TILE_TIMING tile={coordinates[i]} capture={captureTimesMs[i]:0.###}ms " +
                        $"hierarchy={hierarchyTimesMs[i]:0.###}ms mesh={meshTimesMs[i]:0.###}ms " +
                        $"nodes={adaptiveData.Statistics.GeneratedNodes} " +
                        $"leaves={adaptiveData.Statistics.LeafNodes} " +
                        $"budgetLeaves={adaptiveData.Statistics.BudgetLimitedLeaves} " +
                        $"triangles={triangleCounts[i]} sourceVersion={sourceVersion}");
                }

                snapshots[i] = null!;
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
            double totalHierarchyMs = 0d;
            double totalMeshMs = 0d;
            double maxTileMs = 0d;
            int packetCount = 0;
            long triangleCount = 0;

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

                if (triangleCounts[i] > 0)
                    packetCount++;
                triangleCount += triangleCounts[i];
                totalHierarchyMs += hierarchyTimesMs[i];
                totalMeshMs += meshTimesMs[i];
                maxTileMs = Math.Max(
                    maxTileMs,
                    captureTimesMs[i] + hierarchyTimesMs[i] + meshTimesMs[i]);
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

            TerrainBaseDensityCacheStatistics cacheAfter = world.BaseDensityCacheStatistics;
            TerrainDiagnostics.Meshing(
                $"CACHE_BATCH pages={cacheAfter.Pages}/{cacheAfter.Capacity} " +
                $"misses=+{cacheAfter.Misses - cacheBefore.Misses} " +
                $"evictions=+{cacheAfter.Evictions - cacheBefore.Evictions} " +
                $"sampleHits=+{cacheAfter.SampleHits - cacheBefore.SampleHits} " +
                $"samplesComputed=+{cacheAfter.SamplesComputed - cacheBefore.SamplesComputed} " +
                $"bytes={cacheAfter.Bytes}");

            TerrainDiagnostics.Meshing(
                $"WORLD_BATCH_BUILD_READY tiles={coordinates.Length} workers={workerCount} " +
                $"packets={packetCount} triangles={triangleCount} " +
                $"nodes={batchStatistics.GeneratedNodes} leaves={batchStatistics.LeafNodes} " +
                $"storedCorners={batchStatistics.StoredCornerValues}/{batchStatistics.DenseEquivalentSamples} " +
                $"fallbackTiles={batchStatistics.BudgetFallbackTiles} " +
                $"capture={captureTimesMs.Sum():0.###}ms hierarchy={totalHierarchyMs:0.###}ms " +
                $"mesh={totalMeshMs:0.###}ms maxTile={maxTileMs:0.###}ms " +
                $"sharedNodes={sharedNodeCache.Count} sharedHits={sharedNodeCache.Hits} " +
                $"sharedMisses={sharedNodeCache.Misses} " +
                $"wall={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}ms");

            return batchStatistics;
        });
    }

    internal readonly record struct TerrainTilePriority(
        bool FrustumVisible,
        float DistanceSquared,
        TerrainChunkCoord Coordinate);

    private readonly record struct TerrainTileBuildResult(
        TerrainChunkCoord Coordinate,
        long Generation,
        long SourceVersion,
        TerrainSurfacePacket? Packet);

    private sealed class TerrainCaptureBatch(
        TerrainChunkCoord[] coordinates,
        long[] generations,
        TerrainTileSnapshot[] snapshots,
        double[] captureTimesMs,
        TerrainBaseDensityCacheStatistics cacheBefore,
        long worldVersion,
        int startCoordinateIndex)
    {
        public int StartCoordinateIndex { get; } = startCoordinateIndex;
        public TerrainChunkCoord[] Coordinates { get; } = coordinates;
        public long[] Generations { get; } = generations;
        public TerrainTileSnapshot[] Snapshots { get; } = snapshots;
        public double[] CaptureTimesMs { get; } = captureTimesMs;
        public TerrainBaseDensityCacheStatistics CacheBefore { get; } = cacheBefore;
        public long WorldVersion { get; } = worldVersion;
        public long StartedAt { get; } = Stopwatch.GetTimestamp();
        public int NextIndex;
        public int CaptureFrames;
        public int NextProgressLogAt = 16_384;
        public double CaptureWorkMs;
    }

}
