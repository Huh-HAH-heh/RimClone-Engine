using System.Diagnostics;
using System.Numerics;

using RimClone.Engine.Diagnostics;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainWorldScene
{
    // A camera window is built as one atomic set and published together.
    // Parallelism remains bounded so density-page working memory stays bounded.
    private const int MaxConcurrentTileBuilds = 7;
    private const int MaxSnapshotsPerFrame = 512;
    private const double SnapshotCaptureBudgetMs = 1.5d;
    private const int ViewRadiusQuantizationTiles = 4;
    private const int VerticalSelectionCacheCapacity = 65_536;
    private const int AdaptiveMinimumLevel = 2;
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
    private Task<TerrainDetailBatch>? _pendingDetailBuild;
    private int _detailCenterTileX = int.MinValue;
    private int _detailCenterTileZ = int.MinValue;
    private int _detailRadiusTiles = int.MinValue;
    private long _nextTileGeneration;
    private TerrainAdaptiveBuildStatistics _lastAdaptiveStatistics;

    public TerrainStorageStatistics StorageStatistics => _world.GetStorageStatistics();
    public TerrainAdaptiveBuildStatistics AdaptiveStatistics => _lastAdaptiveStatistics;
    public TerrainBaseDensityCacheStatistics BaseDensityCacheStatistics => _world.BaseDensityCacheStatistics;
    internal TerrainWorldData WorldForRaycast => _world;
    public bool UseDetailedSurface => true;
    public bool IsBuildingDetail =>
        _pendingCaptureBatch is not null || _pendingDetailBuild is not null;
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
                $"WORLD_WINDOW_BUILD_APPLY tiles={batch.Coordinates.Length} " +
                $"packets={batch.Packets.Count(packet => packet is not null)} " +
                $"triangles={batch.Packets.Sum(packet => (long)(packet?.TriangleCount ?? 0))} " +
                $"residentBefore={_detailPackets.Count} dirtyBefore={_dirtyDetailTiles.Count}");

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
                $"tiles={nextCoordinates.Length} cameraDistance={cameraDistance:0.0}m pitch={cameraPitch:0.00}");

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
            _detailCoordinates = nextCoordinates;
            _desiredDetailTiles = nextSet;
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
    }

    private long GetTileGeneration(TerrainChunkCoord coordinate) =>
        _tileGenerations.TryGetValue(coordinate, out long generation) ? generation : 0;

    private void ScheduleMissingDetailTiles()
    {
        if (_pendingDetailBuild is not null || _detailCoordinates.Length == 0)
            return;

        if (_pendingCaptureBatch is null)
        {
            if (_knownDetailTiles.Count == _detailCoordinates.Length &&
                _dirtyDetailTiles.Count == 0)
                return;

            var coordinates = new List<TerrainChunkCoord>(_detailCoordinates.Length);
            for (int i = 0; i < _detailCoordinates.Length; i++)
            {
                TerrainChunkCoord coordinate = _detailCoordinates[i];
                if (!_knownDetailTiles.Contains(coordinate) ||
                    _dirtyDetailTiles.Contains(coordinate))
                    coordinates.Add(coordinate);
            }

            if (coordinates.Count == 0)
                return;

            var tileCoordinates = coordinates.ToArray();
            var generations = new long[tileCoordinates.Length];
            for (int i = 0; i < tileCoordinates.Length; i++)
            {
                TerrainChunkCoord coordinate = tileCoordinates[i];
                if (!_tileGenerations.TryGetValue(coordinate, out long generation))
                {
                    generation = ++_nextTileGeneration;
                    _tileGenerations.Add(coordinate, generation);
                }

                generations[i] = generation;
            }

            TerrainBaseDensityCacheStatistics cacheBefore = _world.BaseDensityCacheStatistics;
            _pendingCaptureBatch = new TerrainCaptureBatch(
                tileCoordinates,
                generations,
                new TerrainTileSnapshot[tileCoordinates.Length],
                new double[tileCoordinates.Length],
                cacheBefore,
                _world.Version);

            TerrainDiagnostics.Meshing(
                $"WORLD_WINDOW_CAPTURE_START tiles={tileCoordinates.Length} " +
                $"windowTiles={_detailCoordinates.Length} " +
                $"version={_world.Version} limit={MaxSnapshotsPerFrame}/frame " +
                $"budget={SnapshotCaptureBudgetMs:0.0}ms");
        }

        TerrainCaptureBatch batch = _pendingCaptureBatch;
        if (batch.WorldVersion != _world.Version)
        {
            TerrainDiagnostics.Meshing(
                $"WORLD_WINDOW_CAPTURE_RESTART reason=world-version " +
                $"captured={batch.NextIndex}/{batch.Coordinates.Length} " +
                $"snapshotVersion={batch.WorldVersion} currentVersion={_world.Version}");
            _pendingCaptureBatch = null;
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

            if ((capturedThisFrame & 15) == 0 &&
                Stopwatch.GetElapsedTime(frameStarted).TotalMilliseconds >= SnapshotCaptureBudgetMs)
                break;
        }

        batch.CaptureFrames++;
        if (batch.NextIndex < batch.Coordinates.Length)
        {
            if (batch.NextIndex >= batch.NextProgressLogAt)
            {
                TerrainDiagnostics.Meshing(
                    $"WORLD_WINDOW_CAPTURE_PROGRESS captured={batch.NextIndex}/{batch.Coordinates.Length} " +
                    $"frame={batch.CaptureFrames} work={batch.CaptureWorkMs:0.###}ms");
                batch.NextProgressLogAt += 16_384;
            }
            return;
        }

        _pendingCaptureBatch = null;
        for (int i = 0; i < batch.Coordinates.Length; i++)
            _dirtyDetailTiles.Remove(batch.Coordinates[i]);

        double captureSpanMs = Stopwatch.GetElapsedTime(batch.StartedAt).TotalMilliseconds;
        TerrainDiagnostics.Meshing(
            $"WORLD_WINDOW_CAPTURE_READY tiles={batch.Coordinates.Length} " +
            $"frames={batch.CaptureFrames} work={batch.CaptureWorkMs:0.###}ms " +
            $"span={captureSpanMs:0.###}ms");

        TerrainDiagnostics.Meshing(
            $"WORLD_WINDOW_BUILD_START tiles={batch.Coordinates.Length} " +
            $"windowTiles={_detailCoordinates.Length} " +
            $"workers={Math.Clamp(Environment.ProcessorCount - 1, 1, MaxConcurrentTileBuilds)} " +
            $"capture={batch.CaptureWorkMs:0.###}ms captureSpan={captureSpanMs:0.###}ms " +
            $"cachePages={batch.CacheBefore.Pages}/{batch.CacheBefore.Capacity} " +
            $"worldVersion={batch.WorldVersion} " +
            $"firstTiles={string.Join(",", batch.Coordinates.Take(8))} " +
            $"omitted={Math.Max(0, batch.Coordinates.Length - 8)}");

        var sharedNodeCache = new TerrainSourceHierarchy.SharedNodeCache();
        _pendingDetailBuild = BuildDetailBatchAsync(
            batch.Coordinates,
            batch.Generations,
            batch.Snapshots,
            batch.CaptureTimesMs,
            _world,
            batch.CacheBefore,
            sharedNodeCache);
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
        _detailCoordinates = [];
        _desiredDetailTiles.Clear();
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

        var coordinates = new List<TerrainChunkCoord>(horizontalColumnCapacity * 3);
        int selectedColumns = 0;

        // Centre-first X/Z rings; each column contributes only its local
        // surface band plus authored cave/cliff and sparse-edit intervals.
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

            TerrainVerticalTileSelection selection = GetCachedVerticalTileSelection(x, z, tileCountY);
            ulong mask = selection.TileMask | _world.GetEditedVerticalTileMask(x, z);
            if (mask == 0UL)
                continue;

            selectedColumns++;
            int preferredY = Math.Clamp(selection.PreferredTileY, 0, tileCountY - 1);
            if (tileCountY > 64)
            {
                for (int y = 0; y < tileCountY; y++)
                    coordinates.Add(new TerrainChunkCoord(x, y, z));
                continue;
            }

            for (int offset = 0; offset < tileCountY; offset++)
            {
                int below = preferredY - offset;
                if ((uint)below < (uint)tileCountY && (mask & (1UL << below)) != 0)
                    coordinates.Add(new TerrainChunkCoord(x, below, z));

                int above = preferredY + offset;
                if (offset != 0 && (uint)above < (uint)tileCountY &&
                    (mask & (1UL << above)) != 0)
                    coordinates.Add(new TerrainChunkCoord(x, above, z));
            }
        }

        int fullHeightTileCount = selectedColumns * tileCountY;
        int skippedTiles = Math.Max(0, fullHeightTileCount - coordinates.Count);
        double reductionPercent = fullHeightTileCount == 0
            ? 0d
            : skippedTiles * 100d / fullHeightTileCount;
        TerrainDiagnostics.Meshing(
            $"VERTICAL_SELECTION columns={selectedColumns} candidates={coordinates.Count} " +
            $"fullHeightEquivalent={fullHeightTileCount} skipped={skippedTiles} " +
            $"reduction={reductionPercent:0.0}% maskCache={_verticalSelectionCache.Count}/{VerticalSelectionCacheCapacity}");

        return coordinates.ToArray();
    }

    private TerrainVerticalTileSelection GetCachedVerticalTileSelection(
        int tileX, int tileZ, int tileCountY)
    {
        TerrainChunkColumnCoord key = new(tileX, tileZ);
        if (_verticalSelectionCache.TryGetValue(key, out TerrainVerticalTileSelection cached))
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

    private static Task<TerrainDetailBatch> BuildDetailBatchAsync(
        TerrainChunkCoord[] coordinates,
        long[] generations,
        TerrainTileSnapshot[] snapshots,
        double[] captureTimesMs,
        TerrainWorldData world,
        TerrainBaseDensityCacheStatistics cacheBefore,
        TerrainSourceHierarchy.SharedNodeCache sharedNodeCache)
    {
        return Task.Run(() =>
        {
            long started = Stopwatch.GetTimestamp();
            var packets = new TerrainSurfacePacket?[coordinates.Length];
            var adaptiveStats = new TerrainHierarchyStatistics[coordinates.Length];
            var hierarchyTimesMs = new double[coordinates.Length];
            var meshTimesMs = new double[coordinates.Length];
            // A tile snapshot may touch up to 64 pages; seven concurrent
            // snapshots fit inside the 512-page density cache working set.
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
                    coreBounds.Expand(1 << AdaptiveMinimumLevel);

                long hierarchyStarted = Stopwatch.GetTimestamp();
                TerrainHierarchyBuildResult adaptiveData = TerrainSourceHierarchy.Build(
                    snapshot,
                    sourceBounds,
                    maxNodeCount: 32_768,
                    minimumLevel: AdaptiveMinimumLevel,
                    maximumInterpolationErrorMeters: AdaptiveMaximumErrorMeters,
                    sharedNodeCache: sharedNodeCache);
                hierarchyTimesMs[i] =
                    Stopwatch.GetElapsedTime(hierarchyStarted).TotalMilliseconds;

                long meshStarted = Stopwatch.GetTimestamp();
                packets[i] = TerrainAdaptiveChunkMesher.Build(
                    snapshot, adaptiveData, coordinates[i]);
                meshTimesMs[i] =
                    Stopwatch.GetElapsedTime(meshStarted).TotalMilliseconds;
                adaptiveStats[i] = adaptiveData.Statistics;

                // Keep large world-window builds from generating one log line
                // for every tiny/empty tile. Detailed records are reserved for
                // slow or budget-limited work; the window summary covers totals.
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
                        $"triangles={packets[i]?.TriangleCount ?? 0} " +
                        $"sourceVersion={sourceVersion}");
                }

                // A single snapshot is only read by its assigned worker.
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
                $"WORLD_WINDOW_BUILD_READY tiles={coordinates.Length} workers={workerCount} " +
                $"packets={packets.Count(packet => packet is not null)} " +
                $"triangles={packets.Sum(packet => (long)(packet?.TriangleCount ?? 0))} " +
                $"nodes={batchStatistics.GeneratedNodes} leaves={batchStatistics.LeafNodes} " +
                $"storedCorners={batchStatistics.StoredCornerValues}/{batchStatistics.DenseEquivalentSamples} " +
                $"fallbackTiles={batchStatistics.BudgetFallbackTiles} " +
                $"capture={captureTimesMs.Sum():0.###}ms hierarchy={totalHierarchyMs:0.###}ms " +
                $"mesh={totalMeshMs:0.###}ms maxTile={maxTileMs:0.###}ms " +
                $"sharedNodes={sharedNodeCache.Count} sharedHits={sharedNodeCache.Hits} " +
                $"sharedMisses={sharedNodeCache.Misses} " +
                $"wall={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}ms");

            return new TerrainDetailBatch(coordinates, generations, packets, batchStatistics);
        });
    }

    private sealed class TerrainCaptureBatch(
        TerrainChunkCoord[] coordinates,
        long[] generations,
        TerrainTileSnapshot[] snapshots,
        double[] captureTimesMs,
        TerrainBaseDensityCacheStatistics cacheBefore,
        long worldVersion)
    {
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

    private sealed record TerrainDetailBatch(
        TerrainChunkCoord[] Coordinates,
        long[] Generations,
        TerrainSurfacePacket?[] Packets,
        TerrainAdaptiveBuildStatistics AdaptiveStatistics);
}
