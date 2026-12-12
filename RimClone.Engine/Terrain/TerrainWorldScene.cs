using System.Numerics;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainWorldScene
{
    private const float DetailActivationDistanceMeters = 120f;
    private const int DetailRadiusTiles = 1;

    private readonly TerrainWorldData _world;
    private readonly TerrainSurfacePacket _overviewSurfacePacket;
    private readonly Dictionary<TerrainChunkCoord, TerrainSurfacePacket> _detailPackets = new();
    private readonly HashSet<TerrainChunkCoord> _knownDetailTiles = new();

    private TerrainChunkCoord[] _detailCoordinates = [];
    private HashSet<TerrainChunkCoord> _desiredDetailTiles = [];
    private Task<TerrainDetailBatch>? _pendingDetailBuild;
    private int _detailCenterTileX = int.MinValue;
    private int _detailCenterTileZ = int.MinValue;
    private long _detailSourceVersion;

    public TerrainStorageStatistics StorageStatistics => _world.GetStorageStatistics();
    public bool UseDetailedSurface { get; private set; }
    public bool IsBuildingDetail => _pendingDetailBuild is not null;
    public float ActiveMeshStepMeters =>
        UseDetailedSurface ? TerrainGrid.SampleSpacingMeters : TerrainWorldSurfaceBuilder.OverviewStepMeters;

    // X/Z world-space rectangle covered by the detailed tiles: minX, minZ, maxX, maxZ.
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

    public TerrainMeshStatistics MeshStatistics
    {
        get
        {
            if (!UseDetailedSurface)
            {
                return new TerrainMeshStatistics(
                    1,
                    1,
                    _overviewSurfacePacket.Positions.Length,
                    _overviewSurfacePacket.TriangleCount,
                    TerrainSurfaceCache.GetPacketBytes(_overviewSurfacePacket));
            }

            long vertices = _overviewSurfacePacket.Positions.Length;
            long triangles = _overviewSurfacePacket.TriangleCount;
            long cpuBytes = TerrainSurfaceCache.GetPacketBytes(_overviewSurfacePacket);

            foreach (TerrainSurfacePacket packet in _detailPackets.Values)
            {
                vertices += packet.Positions.Length;
                triangles += packet.TriangleCount;
                cpuBytes += TerrainSurfaceCache.GetPacketBytes(packet);
            }

            return new TerrainMeshStatistics(
                _detailCoordinates.Length + 1,
                _detailPackets.Count + 1,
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
        _detailSourceVersion = _world.Version;
    }

    public TerrainSurfacePacket[] BuildInitial() => [_overviewSurfacePacket];

    /// <summary>
    /// Keeps a 3x3 X/Z tile window at the source 20 cm pitch around the camera
    /// target. The far-world overview remains active until every requested tile
    /// has finished building. Only changed tiles are uploaded to the GPU.
    /// </summary>
    public TerrainSurfaceChangeSet UpdateDetail(Vector3 target, float cameraDistance)
    {
        var updated = new List<TerrainSurfacePacket>();
        var removed = new List<TerrainChunkCoord>();

        if (_world.Version != _detailSourceVersion)
        {
            foreach (TerrainChunkCoord coordinate in _detailCoordinates)
                removed.Add(coordinate);

            _detailPackets.Clear();
            _knownDetailTiles.Clear();
            _detailCoordinates = [];
            _desiredDetailTiles.Clear();
            _detailCenterTileX = int.MinValue;
            _detailCenterTileZ = int.MinValue;
            _detailSourceVersion = _world.Version;
            UseDetailedSurface = false;
        }

        if (_pendingDetailBuild is { IsCompleted: true } completedBuild)
        {
            TerrainDetailBatch batch = completedBuild.GetAwaiter().GetResult();
            _pendingDetailBuild = null;

            if (batch.SourceVersion == _world.Version)
            {
                for (int i = 0; i < batch.Coordinates.Length; i++)
                {
                    TerrainChunkCoord coordinate = batch.Coordinates[i];
                    if (!_desiredDetailTiles.Contains(coordinate))
                        continue;

                    _knownDetailTiles.Add(coordinate);
                    TerrainSurfacePacket? packet = batch.Packets[i];
                    if (packet is null)
                        continue;

                    _detailPackets[coordinate] = packet;
                    updated.Add(packet);
                }
            }
        }

        bool detailEnabled =
            float.IsFinite(cameraDistance) &&
            cameraDistance < DetailActivationDistanceMeters;

        if (!detailEnabled)
        {
            foreach (TerrainChunkCoord coordinate in _detailCoordinates)
            {
                removed.Add(coordinate);
                _detailPackets.Remove(coordinate);
                _knownDetailTiles.Remove(coordinate);
            }

            _detailCoordinates = [];
            _desiredDetailTiles.Clear();
            _detailCenterTileX = int.MinValue;
            _detailCenterTileZ = int.MinValue;
            UseDetailedSurface = false;
            updated.Clear();
            return new TerrainSurfaceChangeSet(updated.ToArray(), removed.ToArray());
        }

        int centerTileX = GetTargetTile(target.X, _world.OriginMeters.X, _world.WidthCells);
        int centerTileZ = GetTargetTile(target.Z, _world.OriginMeters.Z, _world.DepthCells);

        if (centerTileX != _detailCenterTileX || centerTileZ != _detailCenterTileZ)
        {
            TerrainChunkCoord[] nextCoordinates = BuildDetailCoordinates(centerTileX, centerTileZ);
            var nextSet = new HashSet<TerrainChunkCoord>(nextCoordinates);

            foreach (TerrainChunkCoord coordinate in _detailCoordinates)
            {
                if (nextSet.Contains(coordinate))
                    continue;

                removed.Add(coordinate);
                _detailPackets.Remove(coordinate);
                _knownDetailTiles.Remove(coordinate);
            }

            _detailCoordinates = nextCoordinates;
            _desiredDetailTiles = nextSet;
            _detailCenterTileX = centerTileX;
            _detailCenterTileZ = centerTileZ;
            UseDetailedSurface = false;
        }

        if (_pendingDetailBuild is null)
        {
            var missing = new List<TerrainChunkCoord>();
            foreach (TerrainChunkCoord coordinate in _detailCoordinates)
                if (!_knownDetailTiles.Contains(coordinate))
                    missing.Add(coordinate);

            if (missing.Count == 0)
            {
                UseDetailedSurface = true;
            }
            else
            {
                var coordinates = missing.ToArray();
                var snapshots = new TerrainTileSnapshot[coordinates.Length];

                for (int i = 0; i < coordinates.Length; i++)
                    snapshots[i] = _world.CaptureTile(coordinates[i]);

                _pendingDetailBuild = BuildDetailBatchAsync(
                    _detailSourceVersion,
                    coordinates,
                    snapshots);
            }
        }

        // A batch can complete on the same frame that the camera crosses
        // into another tile window. Never re-upload packets evicted above.
        for (int i = updated.Count - 1; i >= 0; i--)
            if (!_desiredDetailTiles.Contains(updated[i].Chunk))
                updated.RemoveAt(i);

        return new TerrainSurfaceChangeSet(updated.ToArray(), removed.ToArray());
    }

    private TerrainChunkCoord[] BuildDetailCoordinates(int centerTileX, int centerTileZ)
    {
        int tileCountX = (_world.WidthCells + TerrainGrid.RenderTileCells - 1) /
            TerrainGrid.RenderTileCells;
        int tileCountY = (_world.HeightCells + TerrainGrid.RenderTileCells - 1) /
            TerrainGrid.RenderTileCells;
        int tileCountZ = (_world.DepthCells + TerrainGrid.RenderTileCells - 1) /
            TerrainGrid.RenderTileCells;

        var coordinates = new List<TerrainChunkCoord>(
            (DetailRadiusTiles * 2 + 1) * (DetailRadiusTiles * 2 + 1) * tileCountY);

        for (int z = Math.Max(0, centerTileZ - DetailRadiusTiles);
             z <= Math.Min(tileCountZ - 1, centerTileZ + DetailRadiusTiles);
             z++)
        for (int x = Math.Max(0, centerTileX - DetailRadiusTiles);
             x <= Math.Min(tileCountX - 1, centerTileX + DetailRadiusTiles);
             x++)
        for (int y = 0; y < tileCountY; y++)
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
        long sourceVersion,
        TerrainChunkCoord[] coordinates,
        TerrainTileSnapshot[] snapshots)
    {
        return Task.Run(() =>
        {
            var packets = new TerrainSurfacePacket?[coordinates.Length];
            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1)
            };

            Parallel.For(0, coordinates.Length, options, i =>
            {
                packets[i] = TerrainChunkMesher.Build(snapshots[i], coordinates[i]);
            });

            return new TerrainDetailBatch(sourceVersion, coordinates, packets);
        });
    }

    private sealed record TerrainDetailBatch(
        long SourceVersion,
        TerrainChunkCoord[] Coordinates,
        TerrainSurfacePacket?[] Packets);
}
