namespace RimClone.Engine.Terrain;

internal sealed class TerrainSurfaceCache
{
    private readonly Dictionary<TerrainChunkCoord, TerrainSurfacePacket> _packets = new();
    private readonly HashSet<TerrainChunkCoord> _loadedTiles = new();
    private readonly Dictionary<TerrainChunkCoord, long> _tileGenerations = new();
    private readonly Dictionary<TerrainChunkCoord, TerrainVolumeClip?> _tileClips = new();
    private long _nextTileGeneration;
    private int _loadedTileCount;
    private int _packetCount;
    private long _cpuMeshBytes;
    private long _vertexCount;
    private long _triangleCount;

    public int LoadedTileCount => Volatile.Read(ref _loadedTileCount);
    public TerrainMeshStatistics Statistics => new(
        LoadedTileCount, Volatile.Read(ref _packetCount),
        Interlocked.Read(ref _vertexCount), Interlocked.Read(ref _triangleCount),
        Interlocked.Read(ref _cpuMeshBytes));

    private void SetPacket(TerrainChunkCoord coordinate, TerrainSurfacePacket packet)
    {
        RemovePacket(coordinate);
        _packets[coordinate] = packet;
        Interlocked.Increment(ref _packetCount);
        Interlocked.Add(ref _vertexCount, packet.Positions.Length);
        Interlocked.Add(ref _triangleCount, packet.TriangleCount);
        Interlocked.Add(ref _cpuMeshBytes, GetPacketBytes(packet));
    }

    private void RemovePacket(TerrainChunkCoord coordinate)
    {
        if (!_packets.Remove(coordinate, out TerrainSurfacePacket? packet))
            return;
        Interlocked.Decrement(ref _packetCount);
        Interlocked.Add(ref _vertexCount, -packet.Positions.Length);
        Interlocked.Add(ref _triangleCount, -packet.TriangleCount);
        Interlocked.Add(ref _cpuMeshBytes, -GetPacketBytes(packet));
    }

    internal static long GetPacketBytes(TerrainSurfacePacket packet) =>
        (long)packet.Positions.Length * 24 +
        (long)packet.Indices.Length * sizeof(uint) +
        (long)packet.MaterialIds.Length * sizeof(ushort) +
        (long)packet.Flags.Length * sizeof(ushort);

    public TerrainSurfacePacket[] GetLoadedPackets() => _packets.Values.ToArray();

    public TerrainSurfacePacket[] BuildInitial(
        TerrainWorldData source,
        ReadOnlySpan<TerrainChunkCoord> initialTiles)
    {
        _packets.Clear();
        _loadedTiles.Clear();
        _tileGenerations.Clear();
        _tileClips.Clear();
        Volatile.Write(ref _loadedTileCount, 0);
        Volatile.Write(ref _packetCount, 0);
        Interlocked.Exchange(ref _cpuMeshBytes, 0);
        Interlocked.Exchange(ref _vertexCount, 0);
        Interlocked.Exchange(ref _triangleCount, 0);

        LoadTiles(source, initialTiles);
        return _packets.Values.ToArray();
    }

    public TerrainSurfaceChangeSet LoadTiles(
        TerrainWorldData source,
        ReadOnlySpan<TerrainChunkCoord> coordinates)
    {
        var updated = new List<TerrainSurfacePacket>(coordinates.Length);

        foreach (TerrainChunkCoord coordinate in coordinates)
        {
            if (!_loadedTiles.Add(coordinate))
                continue;

            Interlocked.Increment(ref _loadedTileCount);
            _tileGenerations[coordinate] = ++_nextTileGeneration;
            _tileClips[coordinate] = null;

            TerrainTileSnapshot snapshot = source.CaptureTile(coordinate);
            TerrainSurfacePacket? packet = TerrainChunkMesher.Build(snapshot, coordinate);
            if (packet is null)
                continue;

            SetPacket(coordinate, packet);
            updated.Add(packet);
        }

        return new TerrainSurfaceChangeSet(updated.ToArray(), []);
    }

    public async Task<TerrainSurfaceChangeSet> LoadTilesAsync(
        TerrainWorldData source,
        TerrainChunkCoord[] coordinates,
        TerrainVolumeClip clip)
    {
        if (coordinates.Length == 0)
            return TerrainSurfaceChangeSet.Empty;
        if (!clip.IsValid)
            throw new ArgumentOutOfRangeException(nameof(clip));

        var pending = new List<TerrainChunkCoord>(coordinates.Length);
        foreach (TerrainChunkCoord coordinate in coordinates)
        {
            if (!_loadedTiles.Contains(coordinate))
                pending.Add(coordinate);
        }

        if (pending.Count == 0)
            return TerrainSurfaceChangeSet.Empty;

        var snapshots = new TerrainTileSnapshot[pending.Count];
        var packets = new TerrainSurfacePacket?[pending.Count];

        for (int i = 0; i < pending.Count; i++)
            snapshots[i] = source.CaptureTile(pending[i], clip);

        int nextIndex = -1;
        int workerCount = Math.Min(pending.Count, Math.Max(1, Environment.ProcessorCount - 1));
        var workers = new Task[workerCount];

        for (int worker = 0; worker < workers.Length; worker++)
        {
            workers[worker] = Task.Run(() =>
            {
                while (true)
                {
                    int index = Interlocked.Increment(ref nextIndex);
                    if (index >= pending.Count)
                        return;

                    packets[index] = TerrainChunkMesher.Build(snapshots[index], pending[index]);
                }
            });
        }

        await Task.WhenAll(workers).ConfigureAwait(false);

        var updated = new List<TerrainSurfacePacket>(pending.Count);
        for (int i = 0; i < pending.Count; i++)
        {
            TerrainChunkCoord coordinate = pending[i];
            TerrainSurfacePacket? packet = packets[i];

            if (_loadedTiles.Add(coordinate))
                Interlocked.Increment(ref _loadedTileCount);
            _tileGenerations[coordinate] = ++_nextTileGeneration;
            _tileClips[coordinate] = clip;

            if (packet is null)
                continue;

            SetPacket(coordinate, packet);
            updated.Add(packet);
        }

        return new TerrainSurfaceChangeSet(updated.ToArray(), []);
    }

    public TerrainChunkCoord[] UnloadTiles(ReadOnlySpan<TerrainChunkCoord> coordinates)
    {
        var removed = new List<TerrainChunkCoord>(coordinates.Length);

        foreach (TerrainChunkCoord coordinate in coordinates)
        {
            if (!_loadedTiles.Remove(coordinate))
                continue;

            Interlocked.Decrement(ref _loadedTileCount);
            RemovePacket(coordinate);
            _tileGenerations.Remove(coordinate);
            _tileClips.Remove(coordinate);
            removed.Add(coordinate);
        }

        return removed.ToArray();
    }

    public async Task<TerrainSurfaceBuildResult> BuildDirtyAsync(
        TerrainWorldData source,
        TerrainSampleBounds dirtyBounds)
    {
        if (dirtyBounds.IsEmpty || _loadedTiles.Count == 0)
            return TerrainSurfaceBuildResult.Empty;

        TerrainSampleBounds expanded = dirtyBounds.Expand(TerrainGrid.MesherHalo);
        int maxChunkX = (source.WidthCells - 1) / TerrainGrid.RenderTileCells;
        int maxChunkY = (source.HeightCells - 1) / TerrainGrid.RenderTileCells;
        int maxChunkZ = (source.DepthCells - 1) / TerrainGrid.RenderTileCells;

        int minX = Math.Clamp(Math.Max(0, expanded.MinX) / TerrainGrid.RenderTileCells, 0, maxChunkX);
        int minY = Math.Clamp(Math.Max(0, expanded.MinY) / TerrainGrid.RenderTileCells, 0, maxChunkY);
        int minZ = Math.Clamp(Math.Max(0, expanded.MinZ) / TerrainGrid.RenderTileCells, 0, maxChunkZ);
        int maxX = Math.Clamp(Math.Max(0, expanded.MaxX) / TerrainGrid.RenderTileCells, 0, maxChunkX);
        int maxY = Math.Clamp(Math.Max(0, expanded.MaxY) / TerrainGrid.RenderTileCells, 0, maxChunkY);
        int maxZ = Math.Clamp(Math.Max(0, expanded.MaxZ) / TerrainGrid.RenderTileCells, 0, maxChunkZ);

        var coordinates = new List<TerrainChunkCoord>();
        for (int z = minZ; z <= maxZ; z++)
        for (int y = minY; y <= maxY; y++)
        for (int x = minX; x <= maxX; x++)
        {
            TerrainChunkCoord coordinate = new(x, y, z);
            if (_loadedTiles.Contains(coordinate))
                coordinates.Add(coordinate);
        }

        if (coordinates.Count == 0)
            return TerrainSurfaceBuildResult.Empty;

        var snapshots = new TerrainTileSnapshot[coordinates.Count];
        var generations = new long[coordinates.Count];
        var jobs = new Task<TerrainSurfacePacket?>[coordinates.Count];

        for (int i = 0; i < coordinates.Count; i++)
        {
            TerrainChunkCoord coordinate = coordinates[i];
            _tileClips.TryGetValue(coordinate, out TerrainVolumeClip? clip);
            snapshots[i] = source.CaptureTile(coordinate, clip);
            generations[i] = _tileGenerations[coordinate];
        }

        for (int i = 0; i < jobs.Length; i++)
        {
            TerrainTileSnapshot snapshot = snapshots[i];
            TerrainChunkCoord coordinate = coordinates[i];
            jobs[i] = Task.Run(() => TerrainChunkMesher.Build(snapshot, coordinate));
        }

        TerrainSurfacePacket?[] packets = await Task.WhenAll(jobs).ConfigureAwait(false);
        return new TerrainSurfaceBuildResult(coordinates.ToArray(), generations, packets);
    }

    public TerrainSurfaceChangeSet Commit(TerrainSurfaceBuildResult result)
    {
        var updated = new List<TerrainSurfacePacket>(result.Packets.Length);
        var removed = new List<TerrainChunkCoord>();

        for (int i = 0; i < result.Packets.Length; i++)
        {
            TerrainChunkCoord coordinate = result.Coordinates[i];
            if (!_tileGenerations.TryGetValue(coordinate, out long generation) ||
                generation != result.Generations[i])
                continue;

            TerrainSurfacePacket? next = result.Packets[i];
            if (next is null)
            {
                if (_packets.ContainsKey(coordinate))
                {
                    RemovePacket(coordinate);
                    removed.Add(coordinate);
                }
                continue;
            }

            if (_packets.TryGetValue(coordinate, out TerrainSurfacePacket? current) &&
                current.GeometryHash == next.GeometryHash)
                continue;

            SetPacket(coordinate, next);
            updated.Add(next);
        }

        return new TerrainSurfaceChangeSet(updated.ToArray(), removed.ToArray());
    }
}
