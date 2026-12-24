using System.Numerics;

namespace RimClone.Engine.Terrain;

/// <summary>
/// Immutable view of one terrain source revision for background LOD selection.
/// Storage blocks are copy-on-write and remain alive through this snapshot.
/// The procedural density page cache is concurrent and computes only base density.
/// </summary>
internal sealed class TerrainLodSelectionSnapshot : ITerrainDensityView
{
    private readonly Dictionary<TerrainStorageCoord, TerrainStorageBlock> _blocks;
    private HashSet<TerrainSourceNodeKey>? _storedNodeIndex;
    private readonly TerrainBaseDensityPageCache _baseDensityCache;

    public int WidthCells { get; }
    public int HeightCells { get; }
    public int DepthCells { get; }
    public int WidthSamples => WidthCells + 1;
    public int HeightSamples => HeightCells + 1;
    public int DepthSamples => DepthCells + 1;
    public float WidthMeters { get; }
    public float DepthMeters { get; }
    public Vector3 OriginMeters { get; }
    public long Version { get; }
    internal TerrainBaseDensityPageCache BaseDensityCache => _baseDensityCache;

    internal bool TryGetBlock(
        TerrainStorageCoord coordinate,
        out TerrainStorageBlock? block) =>
        _blocks.TryGetValue(coordinate, out block);

    public TerrainLodSelectionSnapshot(
        int widthSamples,
        int heightSamples,
        int depthSamples,
        Vector3 originMeters,
        float widthMeters,
        float depthMeters,
        long version,
        Dictionary<TerrainStorageCoord, TerrainStorageBlock> blocks,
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

    public ushort GetMaterialId(int x, int y, int z, bool knownSolid)
    {
        if (!knownSolid ||
            (uint)x > (uint)WidthCells ||
            (uint)y > (uint)HeightCells ||
            (uint)z > (uint)DepthCells)
            return 0;

        TerrainStorageCoord coordinate = StorageCoordinate(x, y, z);
        if (_blocks.TryGetValue(coordinate, out TerrainStorageBlock? block) &&
            block.Materials is not null)
            return block.Materials.AsSpan()[TerrainStorageBlock.GetLocalIndex(x, y, z)];

        return TerrainDensitySource.GetMaterialId(
            x, y, z, OriginMeters, WidthMeters, DepthMeters);
    }

    public ushort GetFlags(int x, int y, int z)
    {
        if ((uint)x > (uint)WidthCells ||
            (uint)y > (uint)HeightCells ||
            (uint)z > (uint)DepthCells)
            return 0;

        TerrainStorageCoord coordinate = StorageCoordinate(x, y, z);
        return _blocks.TryGetValue(coordinate, out TerrainStorageBlock? block) &&
               block.Flags is not null
            ? block.Flags.AsSpan()[TerrainStorageBlock.GetLocalIndex(x, y, z)]
            : (ushort)0;
    }

    public bool IntersectsStoredBlocks(in TerrainSourceNodeKey key)
    {
        int level = Math.Max((int)key.Level, 4);
        int size = 1 << level;
        var lookup = new TerrainSourceNodeKey(
            key.X / size * size,
            key.Y / size * size,
            key.Z / size * size,
            (byte)level);
        return GetStoredNodeIndex().Contains(lookup);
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
        HashSet<TerrainSourceNodeKey> storedNodeIndex = GetStoredNodeIndex();
        for (int z = -1; z <= 1; z++)
        for (int y = -1; y <= 1; y++)
        for (int x = -1; x <= 1; x++)
        {
            var key = new TerrainSourceNodeKey(
                originX + x * indexSize,
                originY + y * indexSize,
                originZ + z * indexSize,
                (byte)level);
            if (storedNodeIndex.Contains(key))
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

    internal HashSet<TerrainSourceNodeKey> GetStoredNodeIndex()
    {
        HashSet<TerrainSourceNodeKey>? cached = Volatile.Read(ref _storedNodeIndex);
        if (cached is not null)
            return cached;

        int worldSpan = Math.Max(WidthCells, Math.Max(HeightCells, DepthCells));
        int maxLevel = 0;
        int rootSize = 1;
        while (rootSize < worldSpan)
        {
            rootSize <<= 1;
            maxLevel++;
        }
        maxLevel = Math.Max(maxLevel, 13);

        var index = new HashSet<TerrainSourceNodeKey>(_blocks.Count * 16);
        foreach (TerrainStorageCoord block in _blocks.Keys)
        {
            int x = block.X * TerrainGrid.StorageBlockSize;
            int y = block.Y * TerrainGrid.StorageBlockSize;
            int z = block.Z * TerrainGrid.StorageBlockSize;

            for (int level = 4; level <= maxLevel; level++)
            {
                int size = 1 << level;
                int baseX = x / size * size;
                int baseY = y / size * size;
                int baseZ = z / size * size;
                int xVariants = x > 0 && x % size == 0 ? 2 : 1;
                int yVariants = y > 0 && y % size == 0 ? 2 : 1;
                int zVariants = z > 0 && z % size == 0 ? 2 : 1;

                for (int zs = 0; zs < zVariants; zs++)
                for (int ys = 0; ys < yVariants; ys++)
                for (int xs = 0; xs < xVariants; xs++)
                    index.Add(new TerrainSourceNodeKey(
                        baseX - xs * size,
                        baseY - ys * size,
                        baseZ - zs * size,
                        (byte)level));
            }
        }

        return Interlocked.CompareExchange(ref _storedNodeIndex, index, null) ?? index;
    }

    private static TerrainStorageCoord StorageCoordinate(int x, int y, int z) =>
        new(
            x / TerrainGrid.StorageBlockSize,
            y / TerrainGrid.StorageBlockSize,
            z / TerrainGrid.StorageBlockSize);
}
