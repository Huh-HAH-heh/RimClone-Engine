using System.Diagnostics;
using System.Numerics;

using RimClone.Engine.Diagnostics;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainWorldScene
{
    private const float DetailActivationDistanceMeters = 120f;
    private const int DetailRadiusTiles = 1;
    private const int DetailVerticalRadiusTiles = 1;

    private readonly TerrainWorldData _world;
    private TerrainSurfacePacket _overviewSurfacePacket;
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
    private Task<TerrainSurfacePacket>? _pendingOverviewBuild;
    private int _detailCenterTileX = int.MinValue;
    private int _detailCenterTileY = int.MinValue;
    private int _detailCenterTileZ = int.MinValue;
    private long _nextTileGeneration;
    private bool _overviewDirty;

    public TerrainStorageStatistics StorageStatistics => _world.GetStorageStatistics();
    internal TerrainWorldData WorldForRaycast => _world;
    public bool UseDetailedSurface { get; private set; }
    public bool IsBuildingDetail => _pendingDetailBuild is not null;
    public bool IsBuildingOverview => _pendingOverviewBuild is not null;
    public bool CanEdit => _pendingOverviewBuild is null;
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
    public float ActiveMeshStepMeters =>
        UseDetailedSurface ? TerrainGrid.SampleSpacingMeters : TerrainWorldSurfaceBuilder.OverviewStepMeters;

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
            long vertices = _overviewSurfacePacket.Positions.Length;
            long triangles = _overviewSurfacePacket.TriangleCount;
            long cpuBytes = TerrainSurfaceCache.GetPacketBytes(_overviewSurfacePacket);
            int loadedTiles = 1;

            if (UseDetailedSurface)
            {
                foreach (TerrainSurfacePacket packet in _detailPackets.Values)
                {
                    vertices += packet.Positions.Length;
                    triangles += packet.TriangleCount;
                    cpuBytes += TerrainSurfaceCache.GetPacketBytes(packet);
                    loadedTiles++;
                }
            }

            return new TerrainMeshStatistics(
                loadedTiles,
                loadedTiles,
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
        _overviewSurfacePacket = TerrainWorldSurfaceBuilder.Build(_world);
    }

    public TerrainSurfacePacket[] BuildInitial() => [_overviewSurfacePacket];

    public bool ApplyBrush(
        ITerrainBrush brush,
        in TerrainBrushStroke stroke,
        out TerrainSampleBounds changedBounds)
    {
        ArgumentNullException.ThrowIfNull(brush);
        changedBounds = TerrainSampleBounds.Empty;

        // The far overview builder reads the global block index. Keep world
        // writes on the main thread and pause editing while that snapshot builds.
        if (_pendingOverviewBuild is not null)
        {
            TerrainDiagnostics.Editor(
                $"STROKE_REJECTED reason=overview-build brush={brush.Name} worldVersion={_world.Version}");
            return false;
        }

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

        _overviewDirty = true;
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
        var updated = new List<TerrainSurfacePacket>();
        var removed = new List<TerrainChunkCoord>();

        bool detailEnabled = forceDetail ||
            (float.IsFinite(cameraDistance) &&
             cameraDistance < DetailActivationDistanceMeters);

        if (_pendingDetailBuild is { IsCompleted: true } completedDetailBuild)
        {
            TerrainDetailBatch batch = completedDetailBuild.GetAwaiter().GetResult();
            _pendingDetailBuild = null;

            TerrainDiagnostics.Meshing(
                $"BATCH_APPLY tiles={batch.Coordinates.Length} packets={batch.Packets.Count(packet => packet is not null)} " +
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

                // A complete older mesh is still useful as an immediate preview.
                // Keep the tile dirty so the newest SDF state is rebuilt next.
                if (packet is null && stale && !_detailPackets.ContainsKey(coordinate))
                {
                    _knownDetailTiles.Remove(coordinate);
                    _dirtyDetailTiles.Add(coordinate);
                    TerrainDiagnostics.Meshing(
                        $"STALE_EMPTY_TILE tile={coordinate} builtGeneration={batch.Generations[i]} " +
                        $"currentGeneration={currentGeneration}; overview kept visible until rebuild");
                    continue;
                }

                _knownDetailTiles.Add(coordinate);
                if (packet is null)
                {
                    _detailPackets.Remove(coordinate);
                    removed.Add(coordinate);
                }
                else
                {
                    _detailPackets[coordinate] = packet;
                    updated.Add(packet);
                }

                if (stale)
                {
                    _dirtyDetailTiles.Add(coordinate);
                    TerrainDiagnostics.Meshing(
                        $"STALE_PREVIEW tile={coordinate} builtGeneration={batch.Generations[i]} " +
                        $"currentGeneration={currentGeneration} triangles={packet?.TriangleCount ?? 0}; " +
                        "preview accepted, newest rebuild queued");
                }
                else
                {
                    _dirtyDetailTiles.Remove(coordinate);
                }
            }
        }

        if (_pendingOverviewBuild is { IsCompleted: true } completedOverviewBuild)
        {
            TerrainSurfacePacket packet = completedOverviewBuild.GetAwaiter().GetResult();
            _pendingOverviewBuild = null;

            if (packet.SourceVersion == _world.Version)
            {
                _overviewSurfacePacket = packet;
                _overviewDirty = false;
                updated.Add(packet);
            }
            else
            {
                _overviewDirty = true;
            }
        }

        if (!detailEnabled)
        {
            // Keep the fine window resident until the overview reflects the
            // edit. This avoids exposing an older coarse surface after zoom-out.
            if (_overviewDirty)
            {
                if (_pendingOverviewBuild is null)
                    _pendingOverviewBuild = BuildOverviewAsync(_world);
                UseDetailedSurface = _detailCoordinates.Length > 0 &&
                    _detailCoordinates.All(_knownDetailTiles.Contains);
                return new TerrainSurfaceChangeSet(updated.ToArray(), removed.ToArray());
            }

            // Detail packets completed earlier in this same update are
            // no longer wanted. Do not let Program upload them after eviction.
            for (int i = updated.Count - 1; i >= 0; i--)
                if (updated[i].Chunk.X >= 0)
                    updated.RemoveAt(i);

            RemoveAllDetailTiles(removed);
            UseDetailedSurface = false;
            return new TerrainSurfaceChangeSet(updated.ToArray(), removed.ToArray());
        }

        int targetTileX = GetTargetTile(target.X, _world.OriginMeters.X, _world.WidthCells);
        int targetTileY = GetTargetTile(target.Y, _world.OriginMeters.Y, _world.HeightCells);
        int targetTileZ = GetTargetTile(target.Z, _world.OriginMeters.Z, _world.DepthCells);

        // A dirty overview is only needed when its currently hidden detail
        // footprint is about to move or be evicted. Rebuilding it after every
        // mouse release would block subsequent strokes for a full-world mesh.
        bool targetMovesDetail =
            targetTileX != _detailCenterTileX ||
            targetTileY != _detailCenterTileY ||
            targetTileZ != _detailCenterTileZ;

        if (_overviewDirty && !editingActive && targetMovesDetail)
        {
            if (_pendingOverviewBuild is null)
            {
                TerrainDiagnostics.Meshing(
                    $"OVERVIEW_DEFERRED_BUILD reason=detail-window-move targetTile=({targetTileX},{targetTileY},{targetTileZ})");
                _pendingOverviewBuild = BuildOverviewAsync(_world);
            }

            UseDetailedSurface = _detailCoordinates.Length > 0 &&
                _detailCoordinates.All(_knownDetailTiles.Contains);
            return new TerrainSurfaceChangeSet(updated.ToArray(), removed.ToArray());
        }

        if (!_overviewDirty || !editingActive)
        {
            int centerTileX = targetTileX;
            int centerTileY = targetTileY;
            int centerTileZ = targetTileZ;

            if (centerTileX != _detailCenterTileX ||
                centerTileY != _detailCenterTileY ||
                centerTileZ != _detailCenterTileZ)
            {
                TerrainChunkCoord[] nextCoordinates =
                    BuildDetailCoordinates(centerTileX, centerTileY, centerTileZ);
                var nextSet = new HashSet<TerrainChunkCoord>(nextCoordinates);

                // A batch can finish in the same frame that the window moves.
                // Do not upload packets that are about to be evicted.
                for (int i = updated.Count - 1; i >= 0; i--)
                    if (updated[i].Chunk.X >= 0 && !nextSet.Contains(updated[i].Chunk))
                        updated.RemoveAt(i);

                TerrainDiagnostics.Meshing(
                    $"DETAIL_WINDOW_MOVE from=({_detailCenterTileX},{_detailCenterTileY},{_detailCenterTileZ}) " +
                    $"to=({centerTileX},{centerTileY},{centerTileZ}) tiles={nextCoordinates.Length}");

                foreach (TerrainChunkCoord coordinate in _detailCoordinates)
                {
                    if (nextSet.Contains(coordinate))
                        continue;

                    removed.Add(coordinate);
                    _detailPackets.Remove(coordinate);
                    _knownDetailTiles.Remove(coordinate);
                    _dirtyDetailTiles.Remove(coordinate);
                    _tileGenerations.Remove(coordinate);
                }

                _detailCoordinates = nextCoordinates;
                _desiredDetailTiles = nextSet;
                _detailCenterTileX = centerTileX;
                _detailCenterTileY = centerTileY;
                _detailCenterTileZ = centerTileZ;
            }
        }

        ScheduleMissingDetailTiles();

        UseDetailedSurface = _detailCoordinates.Length > 0 &&
            _detailCoordinates.All(_knownDetailTiles.Contains);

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

        var coordinates = new List<TerrainChunkCoord>();
        foreach (TerrainChunkCoord coordinate in _detailCoordinates)
        {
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
        _detailCenterTileY = int.MinValue;
        _detailCenterTileZ = int.MinValue;
    }

    private TerrainChunkCoord[] BuildDetailCoordinates(
        int centerTileX,
        int centerTileY,
        int centerTileZ)
    {
        int tileCountX = (_world.WidthCells + TerrainGrid.RenderTileCells - 1) /
            TerrainGrid.RenderTileCells;
        int tileCountY = (_world.HeightCells + TerrainGrid.RenderTileCells - 1) /
            TerrainGrid.RenderTileCells;
        int tileCountZ = (_world.DepthCells + TerrainGrid.RenderTileCells - 1) /
            TerrainGrid.RenderTileCells;

        int minY = Math.Max(0, centerTileY - DetailVerticalRadiusTiles);
        int maxY = Math.Min(tileCountY - 1, centerTileY + DetailVerticalRadiusTiles);
        var coordinates = new List<TerrainChunkCoord>(
            (DetailRadiusTiles * 2 + 1) * (DetailRadiusTiles * 2 + 1) *
            (maxY - minY + 1));

        for (int z = Math.Max(0, centerTileZ - DetailRadiusTiles);
             z <= Math.Min(tileCountZ - 1, centerTileZ + DetailRadiusTiles);
             z++)
        for (int x = Math.Max(0, centerTileX - DetailRadiusTiles);
             x <= Math.Min(tileCountX - 1, centerTileX + DetailRadiusTiles);
             x++)
        for (int y = minY; y <= maxY; y++)
            coordinates.Add(new TerrainChunkCoord(x, y, z));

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
            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1)
            };

            Parallel.For(0, coordinates.Length, options, i =>
            {
                long tileStarted = Stopwatch.GetTimestamp();
                packets[i] = TerrainChunkMesher.Build(snapshots[i], coordinates[i]);
                TerrainDiagnostics.Meshing(
                    $"TILE_BUILT tile={coordinates[i]} generation={generations[i]} " +
                    $"sourceVersion={snapshots[i].Version} triangles={packets[i]?.TriangleCount ?? 0} " +
                    $"elapsed={Stopwatch.GetElapsedTime(tileStarted).TotalMilliseconds:0.###}ms");
            });

            TerrainDiagnostics.Meshing(
                $"BATCH_BUILT tiles={coordinates.Length} triangles={packets.Sum(packet => (long)(packet?.TriangleCount ?? 0))} " +
                $"elapsed={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}ms");
            return new TerrainDetailBatch(coordinates, generations, packets);
        });
    }

    private static Task<TerrainSurfacePacket> BuildOverviewAsync(TerrainWorldData world) =>
        Task.Run(() =>
        {
            long started = Stopwatch.GetTimestamp();
            long version = world.Version;
            TerrainDiagnostics.Meshing($"OVERVIEW_START version={version}");
            TerrainSurfacePacket packet = TerrainWorldSurfaceBuilder.Build(world);
            TerrainDiagnostics.Meshing(
                $"OVERVIEW_BUILT sourceVersion={packet.SourceVersion} vertices={packet.Positions.Length} " +
                $"triangles={packet.TriangleCount} elapsed={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}ms");
            return packet;
        });

    private sealed record TerrainDetailBatch(
        TerrainChunkCoord[] Coordinates,
        long[] Generations,
        TerrainSurfacePacket?[] Packets);
}
