namespace RimClone.Engine.Terrain;

/// <summary>
/// CPU surface cache. A tile stays valid until its source dependency bounds
/// change. Dirty rebuilds capture one immutable source revision and mesh only
/// intersecting tiles; camera movement never enters this path.
/// </summary>
internal sealed class TerrainSurfaceCache
{
    private readonly Dictionary<TerrainChunkCoord, TerrainSurfacePacket> _packets = new();

    public TerrainSurfacePacket[] BuildInitial(TerrainSourceSnapshot source)
    {
        if (source.WidthCells % TerrainGrid.RenderTileCells != 0 ||
            source.HeightCells % TerrainGrid.RenderTileCells != 0 ||
            source.DepthCells % TerrainGrid.RenderTileCells != 0)
            throw new InvalidOperationException("Demo field dimensions must align to 32-cell render tiles.");

        _packets.Clear();

        for (int z = 0; z < source.DepthCells; z += TerrainGrid.RenderTileCells)
        for (int y = 0; y < source.HeightCells; y += TerrainGrid.RenderTileCells)
        for (int x = 0; x < source.WidthCells; x += TerrainGrid.RenderTileCells)
        {
            TerrainChunkCoord coordinate = new(
                x / TerrainGrid.RenderTileCells,
                y / TerrainGrid.RenderTileCells,
                z / TerrainGrid.RenderTileCells);

            TerrainSurfacePacket? packet = TerrainChunkMesher.Build(source, coordinate);
            if (packet is not null)
                _packets.Add(coordinate, packet);
        }

        return _packets.Values.ToArray();
    }

    public async Task<TerrainSurfaceChangeSet> RebuildDirtyAsync(
        TerrainSourceSnapshot source,
        TerrainSampleBounds dirtyBounds)
    {
        if (dirtyBounds.IsEmpty)
            return TerrainSurfaceChangeSet.Empty;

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

        List<TerrainChunkCoord> coordinates = new(
            (maxX - minX + 1) * (maxY - minY + 1) * (maxZ - minZ + 1));

        for (int z = minZ; z <= maxZ; z++)
        for (int y = minY; y <= maxY; y++)
        for (int x = minX; x <= maxX; x++)
            coordinates.Add(new TerrainChunkCoord(x, y, z));

        Task<TerrainSurfacePacket?>[] jobs = new Task<TerrainSurfacePacket?>[coordinates.Count];
        for (int i = 0; i < jobs.Length; i++)
        {
            TerrainChunkCoord coordinate = coordinates[i];
            jobs[i] = Task.Run(() => TerrainChunkMesher.Build(source, coordinate));
        }

        TerrainSurfacePacket?[] rebuilt = await Task.WhenAll(jobs).ConfigureAwait(false);
        List<TerrainSurfacePacket> updated = new(rebuilt.Length);
        List<TerrainChunkCoord> removed = new();

        for (int i = 0; i < rebuilt.Length; i++)
        {
            TerrainChunkCoord coordinate = coordinates[i];
            TerrainSurfacePacket? next = rebuilt[i];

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
