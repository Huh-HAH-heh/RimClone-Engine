using System.Numerics;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainTileSnapshot : ITerrainDensityView
{
    private readonly TerrainStorageBlock?[] _blocks;
    private readonly TerrainBaseDensityPage?[] _baseDensityPages;
    private readonly TerrainBaseDensityPageCache _baseDensityCache;
    private readonly HashSet<TerrainSourceNodeKey> _storedNodeIndex;
    private readonly int _minBlockX, _minBlockY, _minBlockZ;
    private readonly int _blocksX, _blocksY, _blocksZ;
    private readonly float _widthMeters, _depthMeters;
    private readonly TerrainVolumeClip? _clip;

    public int WidthSamples { get; }
    public int HeightSamples { get; }
    public int DepthSamples { get; }
    public Vector3 OriginMeters { get; }
    public long Version { get; }
    public float WidthMeters => _widthMeters;
    public float DepthMeters => _depthMeters;
    public bool HasStoredBlocks
    {
        get
        {
            foreach (TerrainStorageBlock? block in _blocks)
                if (block is not null)
                    return true;
            return false;
        }
    }
    public bool CanEvaluateProceduralSdfOnGpu => _clip is null;

    public ulong GetEditedContentHash(
        int minVoxelX, int minVoxelY, int minVoxelZ,
        int pointsPerAxis, int step)
    {
        int minX = Math.Max(0, minVoxelX - step);
        int minY = Math.Max(0, minVoxelY - step);
        int minZ = Math.Max(0, minVoxelZ - step);
        int maxX = Math.Min(WidthSamples - 1, minVoxelX + (pointsPerAxis - 2) * step);
        int maxY = Math.Min(HeightSamples - 1, minVoxelY + (pointsPerAxis - 2) * step);
        int maxZ = Math.Min(DepthSamples - 1, minVoxelZ + (pointsPerAxis - 2) * step);
        if (minX > maxX || minY > maxY || minZ > maxZ)
            return 0;

        int blockMinX = minX / TerrainGrid.StorageBlockSize;
        int blockMinY = minY / TerrainGrid.StorageBlockSize;
        int blockMinZ = minZ / TerrainGrid.StorageBlockSize;
        int blockMaxX = maxX / TerrainGrid.StorageBlockSize;
        int blockMaxY = maxY / TerrainGrid.StorageBlockSize;
        int blockMaxZ = maxZ / TerrainGrid.StorageBlockSize;
        ulong hash = 14695981039346656037UL;
        bool any = false;

        for (int z = blockMinZ; z <= blockMaxZ; z++)
        for (int y = blockMinY; y <= blockMaxY; y++)
        for (int x = blockMinX; x <= blockMaxX; x++)
        {
            int blockIndex = GetBlockIndex(
                x * TerrainGrid.StorageBlockSize,
                y * TerrainGrid.StorageBlockSize,
                z * TerrainGrid.StorageBlockSize);
            TerrainStorageBlock? block = blockIndex >= 0 ? _blocks[blockIndex] : null;
            if (block is null)
                continue;

            any = true;
            hash = Mix(hash, (uint)x);
            hash = Mix(hash, (uint)y);
            hash = Mix(hash, (uint)z);
            hash = Mix(hash, (uint)block.ContentHash);
            hash = Mix(hash, (uint)(block.ContentHash >> 32));
        }

        return !any ? 0UL : hash == 0UL ? 1UL : hash;
    }

    public void CopyGpuEditOverrides(
        Span<uint> destination,
        int pointsPerAxis,
        int minVoxelX,
        int minVoxelY,
        int minVoxelZ,
        int step)
    {
        int requiredWords = checked(pointsPerAxis * pointsPerAxis * pointsPerAxis * 3);
        if (destination.Length < requiredWords)
            throw new ArgumentException("GPU terrain edit override buffer is too small.", nameof(destination));

        destination[..requiredWords].Clear();
        for (int z = 0; z < pointsPerAxis; z++)
        {
            int voxelZ = minVoxelZ + (z - 1) * step;
            if ((uint)voxelZ >= (uint)DepthSamples)
                continue;

            for (int y = 0; y < pointsPerAxis; y++)
            {
                int voxelY = minVoxelY + (y - 1) * step;
                if ((uint)voxelY >= (uint)HeightSamples)
                    continue;

                int row = pointsPerAxis * (y + pointsPerAxis * z);
                for (int x = 0; x < pointsPerAxis; x++)
                {
                    int voxelX = minVoxelX + (x - 1) * step;
                    if ((uint)voxelX >= (uint)WidthSamples)
                        continue;

                    int blockIndex = GetBlockIndex(voxelX, voxelY, voxelZ);
                    if (blockIndex < 0 || _blocks[blockIndex] is not TerrainStorageBlock block)
                        continue;

                    int localIndex = TerrainStorageBlock.GetLocalIndex(voxelX, voxelY, voxelZ);
                    int outputIndex = (row + x) * 3;
                    uint presence = 0;
                    uint materialFlags = 0;

                    if (block.Density is not null)
                    {
                        destination[outputIndex] = unchecked((uint)(int)block.Density.AsSpan()[localIndex]);
                        presence |= 1u;
                    }

                    if (block.Materials is not null)
                    {
                        ushort material = block.Materials.AsSpan()[localIndex];
                        materialFlags |= material == 0 ? 1u : material;
                        presence |= 2u;
                    }

                    if (block.Flags is not null)
                    {
                        materialFlags |= (uint)block.Flags.AsSpan()[localIndex] << 16;
                        presence |= 4u;
                    }

                    destination[outputIndex + 1] = materialFlags;
                    destination[outputIndex + 2] = presence;
                }
            }
        }
    }

    private static ulong Mix(ulong hash, uint value) =>
        unchecked((hash ^ value) * 1099511628211UL);

    public TerrainTileSnapshot(
        int widthSamples, int heightSamples, int depthSamples,
        Vector3 originMeters, long version,
        int minBlockX, int minBlockY, int minBlockZ,
        int blocksX, int blocksY, int blocksZ,
        TerrainStorageBlock?[] blocks,
        float widthMeters,
        float depthMeters,
        TerrainVolumeClip? clip,
        TerrainBaseDensityPageCache baseDensityCache,
        HashSet<TerrainSourceNodeKey> storedNodeIndex)
    {
        WidthSamples = widthSamples;
        HeightSamples = heightSamples;
        DepthSamples = depthSamples;
        OriginMeters = originMeters;
        Version = version;
        _minBlockX = minBlockX;
        _minBlockY = minBlockY;
        _minBlockZ = minBlockZ;
        _blocksX = blocksX;
        _blocksY = blocksY;
        _blocksZ = blocksZ;
        _blocks = blocks;
        _baseDensityPages = new TerrainBaseDensityPage?[blocks.Length];
        _baseDensityCache = baseDensityCache;
        _storedNodeIndex = storedNodeIndex;
        _widthMeters = widthMeters;
        _depthMeters = depthMeters;
        _clip = clip;
    }

    public float GetDensity(int x, int y, int z)
    {
        if ((uint)x >= (uint)WidthSamples || (uint)z >= (uint)DepthSamples)
            return -1f;
        if (y < 0)
            return 8f;
        if (y >= HeightSamples)
            return -1f;
        if (_clip is TerrainVolumeClip clip && !clip.Contains(x, z))
            return -1f;

        int blockIndex = GetBlockIndex(x, y, z);
        TerrainStorageBlock? block = blockIndex >= 0 ? _blocks[blockIndex] : null;
        int localIndex = TerrainStorageBlock.GetLocalIndex(x, y, z);

        if (block?.Density is not null)
            return block.Density.AsSpan()[localIndex] / TerrainGrid.DensityQuantization;

        TerrainStorageCoord pageCoordinate = new(
            x / TerrainGrid.StorageBlockSize,
            y / TerrainGrid.StorageBlockSize,
            z / TerrainGrid.StorageBlockSize);

        if (blockIndex >= 0)
        {
            TerrainBaseDensityPage? page = _baseDensityPages[blockIndex];
            if (page is null)
            {
                page = _baseDensityCache.Get(pageCoordinate);
                _baseDensityPages[blockIndex] = page;
            }

            return page.GetDensity(localIndex, x, y, z);
        }

        // Global hierarchy ancestors probe outside the local tile snapshot.
        // Reuse the same immutable base-density pages rather than rerunning
        // procedural noise for every neighbouring tile traversal.
        return _baseDensityCache.Get(pageCoordinate).GetDensity(localIndex, x, y, z);
    }

    public ushort GetMaterialId(int x, int y, int z) =>
        GetMaterialId(x, y, z, GetDensity(x, y, z) > 0f);

    // The mesher already knows which edge endpoint is solid. Avoid evaluating
    // the expensive procedural density function a second time just to confirm it.
    public ushort GetMaterialId(int x, int y, int z, bool knownSolid)
    {
        if (!knownSolid ||
            (uint)x >= (uint)WidthSamples ||
            (uint)z >= (uint)DepthSamples ||
            (uint)y >= (uint)HeightSamples)
            return 0;

        TerrainStorageBlock? block = GetBlock(x, y, z);
        if (block?.Materials is not null)
            return block.Materials.AsSpan()[TerrainStorageBlock.GetLocalIndex(x, y, z)];

        return TerrainDensitySource.GetMaterialId(x, y, z, OriginMeters, _widthMeters, _depthMeters);
    }

    public ushort GetFlags(int x, int y, int z)
    {
        if ((uint)x >= (uint)WidthSamples ||
            (uint)y >= (uint)HeightSamples ||
            (uint)z >= (uint)DepthSamples)
            return 0;

        TerrainStorageBlock? block = GetBlock(x, y, z);
        ushort flags = block?.Flags is not null
            ? block.Flags.AsSpan()[TerrainStorageBlock.GetLocalIndex(x, y, z)]
            : (ushort)0;

        return flags;
    }


    public bool IntersectsStoredBlocks(in TerrainSourceNodeKey key)
    {
        int indexLevel = Math.Max((int)key.Level, 4);
        int indexSize = 1 << indexLevel;
        var indexKey = new TerrainSourceNodeKey(
            key.X / indexSize * indexSize,
            key.Y / indexSize * indexSize,
            key.Z / indexSize * indexSize,
            (byte)indexLevel);
        return _storedNodeIndex.Contains(indexKey);
    }

    private TerrainStorageBlock? GetBlock(int x, int y, int z)
    {
        int index = GetBlockIndex(x, y, z);
        return index >= 0 ? _blocks[index] : null;
    }

    private int GetBlockIndex(int x, int y, int z)
    {
        int localX = x / TerrainGrid.StorageBlockSize - _minBlockX;
        int localY = y / TerrainGrid.StorageBlockSize - _minBlockY;
        int localZ = z / TerrainGrid.StorageBlockSize - _minBlockZ;

        if ((uint)localX >= (uint)_blocksX ||
            (uint)localY >= (uint)_blocksY ||
            (uint)localZ >= (uint)_blocksZ)
            return -1;

        return localX + localY * _blocksX + localZ * _blocksX * _blocksY;
    }
}
