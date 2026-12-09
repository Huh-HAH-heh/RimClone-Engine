namespace RimClone.Engine.Terrain;

internal sealed class TerrainSurfaceCache
{
    private readonly Dictionary<TerrainChunkCoord, TerrainSurfacePacket> _packets = new();
    private readonly HashSet<TerrainChunkCoord> _loadedTiles = new();
    private readonly Dictionary<TerrainChunkCoord, long> _tileGenerations = new();
    private long _nextTileGeneration;

    public int LoadedTileCount => _loadedTiles.Count;

    public TerrainSurfacePacket[] BuildInitial(TerrainWorldData source)
    {
        if (source.WidthCells % TerrainGrid.RenderTileCells != 0 ||
            source.HeightCells % TerrainGrid.RenderTileCells != 0 ||
            source.DepthCells % TerrainGrid.RenderTileCells != 0)
            throw new InvalidOperationException("Demo field dimensions must align to 32-cell render tiles.");

        _packets.Clear();
        _loadedTiles.Clear();
        _tileGenerations.Clear();

        int tileCount =
            (source.WidthCells / TerrainGrid.RenderTileCells) *
            (source.HeightCells / TerrainGrid.RenderTileCells) *
            (source.DepthCells / TerrainGrid.RenderTileCells);
        var coordinates = new TerrainChunkCoord[tileCount];
        int index = 0;

        for (int z = 0; z < source.DepthCells; z += TerrainGrid.RenderTileCells)
        for (int y = 0; y < source.HeightCells; y += TerrainGrid.RenderTileCells)
        for (int x = 0; x < source.WidthCells; x += TerrainGrid.RenderTileCells)
            coordinates[index++] = new TerrainChunkCoord(
                x / TerrainGrid.RenderTileCells,
                y / TerrainGrid.RenderTileCells,
                z / TerrainGrid.RenderTileCells);

        LoadTiles(source, coordinates);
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

            _tileGenerations[coordinate] = ++_nextTileGeneration;
            TerrainTileSnapshot snapshot = source.CaptureTile(coordinate);
            TerrainSurfacePacket? packet = TerrainChunkMesher.Build(snapshot, coordinate);
            if (packet is null)
                continue;

            _packets[coordinate] = packet;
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

            _packets.Remove(coordinate);
            _tileGenerations.Remove(coordinate);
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
            snapshots[i] = source.CaptureTile(coordinate);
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
                if (_packets.Remove(coordinate))
                    removed.Add(coordinate);
                continue;
            }

            if (_packets.TryGetValue(coordinate, out TerrainSurfacePacket? current) &&
                current.GeometryHash == next.GeometryHash)
                continue;

            _packets[coordinate] = next;
            updated.Add(next);
        }

        return new TerrainSurfaceChangeSet(updated.ToArray(), removed.ToArray());
    }
}
