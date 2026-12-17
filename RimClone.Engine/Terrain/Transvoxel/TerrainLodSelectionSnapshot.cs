using System.Numerics;

namespace RimClone.Engine.Terrain;

/// <summary>
/// Immutable view of one terrain source revision for background LOD selection.
/// Storage blocks are copy-on-write and remain alive through this snapshot.
/// The procedural density page cache is concurrent and computes only base density.
/// </summary>
internal sealed class TerrainLodSelectionSnapshot
{
    private readonly Dictionary<TerrainStorageCoord, TerrainStorageBlock> _blocks;
    private readonly HashSet<TerrainSourceNodeKey> _storedNodeIndex;
    private readonly TerrainBaseDensityPageCache _baseDensityCache;

    public int WidthCells { get; }
    public int HeightCells { get; }
    public int DepthCells { get; }
    public float WidthMeters { get; }
    public float DepthMeters { get; }
    public Vector3 OriginMeters { get; }
    public long Version { get; }

    public TerrainLodSelectionSnapshot(
        int widthSamples,
        int heightSamples,
        int depthSamples,
        Vector3 originMeters,
        float widthMeters,
        float depthMeters,
        long version,
        Dictionary<TerrainStorageCoord, TerrainStorageBlock> blocks,
        HashSet<TerrainSourceNodeKey> storedNodeIndex,
        TerrainBaseDensityPageCache baseDensityCache)
    {
        WidthCells = widthSamples - 1;
        HeightCells = heightSamples - 1;
        DepthCells = depthSamples - 1;
        OriginMeters = originMeters;
        WidthMeters = widthMeters;
        DepthMeters = depthMeters;
        Version = version;
        _blocks = blocks;
        _storedNodeIndex = storedNodeIndex;
        _baseDensityCache = baseDensityCache;
    }

    public float GetDensity(int x, int y, int z)
    {
        if ((uint)x > (uint)WidthCells || (uint)z > (uint)DepthCells)
            return -1f;
        if (y < 0)
            return 8f;
        if (y > HeightCells)
            return -1f;

        TerrainStorageCoord coordinate = StorageCoordinate(x, y, z);
        int localIndex = TerrainStorageBlock.GetLocalIndex(x, y, z);
        if (_blocks.TryGetValue(coordinate, out TerrainStorageBlock? block) &&
            block.Density is not null)
        {
            return block.Density.AsSpan()[localIndex] /
                TerrainGrid.DensityQuantization;
        }

        return _baseDensityCache.Get(coordinate).GetDensity(localIndex, x, y, z);
    }

    public int GetMaximumAllowedLod(
        in TerrainLodNodeKey node,
        int chunkCells,
        int requestedMaximum)
    {
        int level = Math.Max(4, BitOperations.Log2((uint)chunkCells) + node.Lod);
        int indexSize = 1 << level;
        int size = checked(chunkCells << node.Lod);
        int originX = node.X * size / indexSize * indexSize;
        int originY = node.Y * size / indexSize * indexSize;
        int originZ = node.Z * size / indexSize * indexSize;

        // A stride-scaled mesher halo can read an edited page across any face,
        // edge or corner. The index is immutable for this source revision.
        for (int z = -1; z <= 1; z++)
        for (int y = -1; y <= 1; y++)
        for (int x = -1; x <= 1; x++)
        {
            var key = new TerrainSourceNodeKey(
                originX + x * indexSize,
                originY + y * indexSize,
                originZ + z * indexSize,
                (byte)level);
            if (_storedNodeIndex.Contains(key))
                return 0;
        }

        TerrainSampleBounds bounds = node.Bounds(chunkCells);
        float spacing = TerrainGrid.SampleSpacingMeters;
        float minX = bounds.MinX * spacing;
        float minY = bounds.MinY * spacing;
        float minZ = bounds.MinZ * spacing;
        float maxX = bounds.MaxX * spacing;
        float maxY = bounds.MaxY * spacing;
        float maxZ = bounds.MaxZ * spacing;
        float centerX = WidthMeters * 0.5f;
        float centerZ = DepthMeters * 0.5f;

        if (TerrainCaveField.IntersectsPotentialCave(
                minX, minY, minZ, maxX, maxY, maxZ, centerX, centerZ) ||
            TerrainDensitySource.IntersectsPotentialCliff(
                minX, minY, minZ, maxX, maxY, maxZ, centerX, centerZ))
            return 0;

        return requestedMaximum;
    }

    private static TerrainStorageCoord StorageCoordinate(int x, int y, int z) =>
        new(
            x / TerrainGrid.StorageBlockSize,
            y / TerrainGrid.StorageBlockSize,
            z / TerrainGrid.StorageBlockSize);
}
