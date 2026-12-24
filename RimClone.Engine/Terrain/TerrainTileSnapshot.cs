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

        // Iterate only edited storage pages intersecting this node. The old
        // implementation visited every node sample and performed a block-table
        // lookup for each one, even when only one 16³ page was edited.
        int sampleOriginX = minVoxelX - step;
        int sampleOriginY = minVoxelY - step;
        int sampleOriginZ = minVoxelZ - step;
        int sampleMaxX = Math.Min(
            WidthSamples - 1,
            sampleOriginX + (pointsPerAxis - 1) * step);
        int sampleMaxY = Math.Min(
            HeightSamples - 1,
            sampleOriginY + (pointsPerAxis - 1) * step);
        int sampleMaxZ = Math.Min(
            DepthSamples - 1,
            sampleOriginZ + (pointsPerAxis - 1) * step);
        int sampleMinX = Math.Max(0, sampleOriginX);
        int sampleMinY = Math.Max(0, sampleOriginY);
        int sampleMinZ = Math.Max(0, sampleOriginZ);
        if (sampleMinX > sampleMaxX ||
            sampleMinY > sampleMaxY ||
            sampleMinZ > sampleMaxZ)
            return;

        int blockMinX = sampleMinX / TerrainGrid.StorageBlockSize;
        int blockMinY = sampleMinY / TerrainGrid.StorageBlockSize;
        int blockMinZ = sampleMinZ / TerrainGrid.StorageBlockSize;
        int blockMaxX = sampleMaxX / TerrainGrid.StorageBlockSize;
        int blockMaxY = sampleMaxY / TerrainGrid.StorageBlockSize;
        int blockMaxZ = sampleMaxZ / TerrainGrid.StorageBlockSize;

        for (int blockZ = blockMinZ; blockZ <= blockMaxZ; blockZ++)
        for (int blockY = blockMinY; blockY <= blockMaxY; blockY++)
        for (int blockX = blockMinX; blockX <= blockMaxX; blockX++)
        {
            int blockOriginX = blockX * TerrainGrid.StorageBlockSize;
            int blockOriginY = blockY * TerrainGrid.StorageBlockSize;
            int blockOriginZ = blockZ * TerrainGrid.StorageBlockSize;
            int blockIndex = GetBlockIndex(blockOriginX, blockOriginY, blockOriginZ);
            if (blockIndex < 0 ||
                _blocks[blockIndex] is not TerrainStorageBlock block)
                continue;

            int xStart = Math.Max(
                0,
                CeilingDiv(blockOriginX - sampleOriginX, step));
            int yStart = Math.Max(
                0,
                CeilingDiv(blockOriginY - sampleOriginY, step));
            int zStart = Math.Max(
                0,
                CeilingDiv(blockOriginZ - sampleOriginZ, step));
            int xEnd = Math.Min(
                pointsPerAxis - 1,
                FloorDiv(
                    Math.Min(WidthSamples - 1, blockOriginX + TerrainGrid.StorageBlockSize - 1) -
                    sampleOriginX,
                    step));
            int yEnd = Math.Min(
                pointsPerAxis - 1,
                FloorDiv(
                    Math.Min(HeightSamples - 1, blockOriginY + TerrainGrid.StorageBlockSize - 1) -
                    sampleOriginY,
                    step));
            int zEnd = Math.Min(
                pointsPerAxis - 1,
                FloorDiv(
                    Math.Min(DepthSamples - 1, blockOriginZ + TerrainGrid.StorageBlockSize - 1) -
                    sampleOriginZ,
                    step));
            if (xStart > xEnd || yStart > yEnd || zStart > zEnd)
                continue;

            ReadOnlySpan<short> density = block.Density is null
                ? ReadOnlySpan<short>.Empty
                : block.Density.AsSpan();
            ReadOnlySpan<ushort> materials = block.Materials is null
                ? ReadOnlySpan<ushort>.Empty
                : block.Materials.AsSpan();
            ReadOnlySpan<ushort> flags = block.Flags is null
                ? ReadOnlySpan<ushort>.Empty
                : block.Flags.AsSpan();

            for (int z = zStart; z <= zEnd; z++)
            {
                int voxelZ = sampleOriginZ + z * step;
                for (int y = yStart; y <= yEnd; y++)
                {
                    int voxelY = sampleOriginY + y * step;
                    int row = pointsPerAxis * (y + pointsPerAxis * z);
                    for (int x = xStart; x <= xEnd; x++)
                    {
                        int voxelX = sampleOriginX + x * step;
                        int localIndex = TerrainStorageBlock.GetLocalIndex(
                            voxelX, voxelY, voxelZ);
                        int outputIndex = (row + x) * 3;
                        uint presence = 0;
                        uint materialFlags = 0;

                        if (!density.IsEmpty)
                        {
                            destination[outputIndex] =
                                unchecked((uint)(int)density[localIndex]);
                            presence |= 1u;
                        }

                        if (!materials.IsEmpty)
                        {
                            ushort material = materials[localIndex];
                            materialFlags |= material == 0 ? 1u : material;
                            presence |= 2u;
                        }

                        if (!flags.IsEmpty)
                        {
                            materialFlags |= (uint)flags[localIndex] << 16;
                            presence |= 4u;
                        }

                        destination[outputIndex + 1] = materialFlags;
                        destination[outputIndex + 2] = presence;
                    }
                }
            }
        }
    }

    private static ulong Mix(ulong hash, uint value) =>
        unchecked((hash ^ value) * 1099511628211UL);

    private static int FloorDiv(int value, int positiveDivisor) =>
        value >= 0
            ? value / positiveDivisor
            : -((-value + positiveDivisor - 1) / positiveDivisor);

    private static int CeilingDiv(int value, int positiveDivisor) =>
        value >= 0
            ? (value + positiveDivisor - 1) / positiveDivisor
            : -((-value) / positiveDivisor);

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
