using System.Numerics;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainTileSnapshot : ITerrainDensityView
{
    private readonly TerrainStorageBlock?[] _blocks;
    private readonly TerrainBaseDensityPage?[] _baseDensityPages;
    private readonly TerrainBaseDensityPageCache _baseDensityCache;
    private readonly HashSet<TerrainSourceNodeKey> _storedNodeIndex;
    private readonly TerrainLodSelectionSnapshot? _sharedSource;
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
            if (_sharedSource is null)
            {
                foreach (TerrainStorageBlock? block in _blocks)
                    if (block is not null)
                        return true;
                return false;
            }

            for (int z = 0; z < _blocksZ; z++)
            for (int y = 0; y < _blocksY; y++)
            for (int x = 0; x < _blocksX; x++)
            {
                var coordinate = new TerrainStorageCoord(
                    _minBlockX + x,
                    _minBlockY + y,
                    _minBlockZ + z);
                if (_sharedSource.TryGetBlock(coordinate, out _))
                    return true;
            }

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
            if (!TryGetStorageBlock(x, y, z, out TerrainStorageBlock? block))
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

    private const int GpuEditPageVoxelCount =
        TerrainGrid.StorageBlockSize * TerrainGrid.StorageBlockSize * TerrainGrid.StorageBlockSize;
    private const int GpuEditPageWords = GpuEditPageVoxelCount * 3;
    private const int GpuEditPageHeaderWords = 2;

    private void GetGpuEditPageBounds(
        int pointsPerAxis,
        int minVoxelX,
        int minVoxelY,
        int minVoxelZ,
        int step,
        out int sampleOriginX,
        out int sampleOriginY,
        out int sampleOriginZ,
        out int blockMinX,
        out int blockMinY,
        out int blockMinZ,
        out int blockMaxX,
        out int blockMaxY,
        out int blockMaxZ)
    {
        sampleOriginX = minVoxelX - step;
        sampleOriginY = minVoxelY - step;
        sampleOriginZ = minVoxelZ - step;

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
        {
            blockMinX = blockMinY = blockMinZ = 0;
            blockMaxX = blockMaxY = blockMaxZ = -1;
            return;
        }

        blockMinX = sampleMinX / TerrainGrid.StorageBlockSize;
        blockMinY = sampleMinY / TerrainGrid.StorageBlockSize;
        blockMinZ = sampleMinZ / TerrainGrid.StorageBlockSize;
        blockMaxX = sampleMaxX / TerrainGrid.StorageBlockSize;
        blockMaxY = sampleMaxY / TerrainGrid.StorageBlockSize;
        blockMaxZ = sampleMaxZ / TerrainGrid.StorageBlockSize;
    }

    public int GetGpuEditOverrideWordCount(
        int pointsPerAxis,
        int minVoxelX,
        int minVoxelY,
        int minVoxelZ,
        int step)
    {
        GetGpuEditPageBounds(
            pointsPerAxis,
            minVoxelX,
            minVoxelY,
            minVoxelZ,
            step,
            out _,
            out _,
            out _,
            out int blockMinX,
            out int blockMinY,
            out int blockMinZ,
            out int blockMaxX,
            out int blockMaxY,
            out int blockMaxZ);

        int pageCount = 0;
        for (int z = blockMinZ; z <= blockMaxZ; z++)
        for (int y = blockMinY; y <= blockMaxY; y++)
        for (int x = blockMinX; x <= blockMaxX; x++)
            if (TryGetStorageBlock(x, y, z, out _))
                pageCount++;

        return pageCount == 0
            ? 0
            : checked(1 + pageCount *
                (GpuEditPageHeaderWords + GpuEditPageWords));
    }

    public int CopyGpuEditOverrides(
        Span<uint> destination,
        int pointsPerAxis,
        int minVoxelX,
        int minVoxelY,
        int minVoxelZ,
        int step)
    {
        GetGpuEditPageBounds(
            pointsPerAxis,
            minVoxelX,
            minVoxelY,
            minVoxelZ,
            step,
            out _,
            out _,
            out _,
            out int blockMinX,
            out int blockMinY,
            out int blockMinZ,
            out int blockMaxX,
            out int blockMaxY,
            out int blockMaxZ);

        int pageCount = 0;
        for (int z = blockMinZ; z <= blockMaxZ; z++)
        for (int y = blockMinY; y <= blockMaxY; y++)
        for (int x = blockMinX; x <= blockMaxX; x++)
            if (TryGetStorageBlock(x, y, z, out _))
                pageCount++;

        if (pageCount == 0)
            return 0;

        int requiredWords = checked(1 + pageCount *
            (GpuEditPageHeaderWords + GpuEditPageWords));
        if (destination.Length < requiredWords)
            throw new ArgumentException(
                "GPU terrain edited-page payload is too small.",
                nameof(destination));

        destination[..requiredWords].Clear();
        destination[0] = checked((uint)pageCount);

        int blocksX = (WidthSamples + TerrainGrid.StorageBlockSize - 1) /
            TerrainGrid.StorageBlockSize;
        int blocksY = (HeightSamples + TerrainGrid.StorageBlockSize - 1) /
            TerrainGrid.StorageBlockSize;
        int pageIndex = 0;

        // Header records are emitted in z/y/x order, which is ascending order
        // for the packed block key consumed by the shader's binary search.
        for (int blockZ = blockMinZ; blockZ <= blockMaxZ; blockZ++)
        for (int blockY = blockMinY; blockY <= blockMaxY; blockY++)
        for (int blockX = blockMinX; blockX <= blockMaxX; blockX++)
        {
            if (!TryGetStorageBlock(
                    blockX, blockY, blockZ, out TerrainStorageBlock? block))
                continue;

            int headerOffset = 1 + pageIndex * GpuEditPageHeaderWords;
            int dataOffset = checked(
                1 + pageCount * GpuEditPageHeaderWords +
                pageIndex * GpuEditPageWords);
            uint blockKey = checked((uint)(
                blockX + blocksX * (blockY + blocksY * blockZ)));

            destination[headerOffset] = blockKey;
            destination[headerOffset + 1] = checked((uint)dataOffset);

            ReadOnlySpan<short> density = block.Density is null
                ? ReadOnlySpan<short>.Empty
                : block.Density.AsSpan();
            ReadOnlySpan<ushort> materials = block.Materials is null
                ? ReadOnlySpan<ushort>.Empty
                : block.Materials.AsSpan();
            ReadOnlySpan<ushort> flags = block.Flags is null
                ? ReadOnlySpan<ushort>.Empty
                : block.Flags.AsSpan();

            Span<uint> pageWords = destination.Slice(
                dataOffset, GpuEditPageWords);
            for (int voxel = 0; voxel < GpuEditPageVoxelCount; voxel++)
            {
                int output = voxel * 3;
                uint presence = 0;
                uint materialFlags = 0;

                if (!density.IsEmpty)
                {
                    pageWords[output] = unchecked((uint)(int)density[voxel]);
                    presence |= 1u;
                }

                if (!materials.IsEmpty)
                {
                    ushort material = materials[voxel];
                    materialFlags |= material == 0 ? 1u : material;
                    presence |= 2u;
                }

                if (!flags.IsEmpty)
                {
                    materialFlags |= (uint)flags[voxel] << 16;
                    presence |= 4u;
                }

                pageWords[output + 1] = materialFlags;
                pageWords[output + 2] = presence;
            }

            pageIndex++;
        }

        if (pageIndex != pageCount)
            throw new InvalidOperationException(
                "GPU terrain edited-page count changed during immutable snapshot capture.");

        return requiredWords;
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

    internal TerrainTileSnapshot(
        TerrainLodSelectionSnapshot sharedSource,
        int minBlockX,
        int minBlockY,
        int minBlockZ,
        int blocksX,
        int blocksY,
        int blocksZ)
    {
        ArgumentNullException.ThrowIfNull(sharedSource);
        WidthSamples = sharedSource.WidthSamples;
        HeightSamples = sharedSource.HeightSamples;
        DepthSamples = sharedSource.DepthSamples;
        OriginMeters = sharedSource.OriginMeters;
        Version = sharedSource.Version;
        _minBlockX = minBlockX;
        _minBlockY = minBlockY;
        _minBlockZ = minBlockZ;
        _blocksX = blocksX;
        _blocksY = blocksY;
        _blocksZ = blocksZ;
        _blocks = Array.Empty<TerrainStorageBlock?>();
        // The shared source snapshot owns the base-density page cache. Avoid a
        // per-node reference array for captures that share the same revision.
        _baseDensityPages = Array.Empty<TerrainBaseDensityPage?>();
        _baseDensityCache = sharedSource.BaseDensityCache;
        _storedNodeIndex = sharedSource.GetStoredNodeIndex();
        _sharedSource = sharedSource;
        _widthMeters = sharedSource.WidthMeters;
        _depthMeters = sharedSource.DepthMeters;
        _clip = null;
    }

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
        _sharedSource = null;
        _storedNodeIndex = storedNodeIndex;
        _widthMeters = widthMeters;
        _depthMeters = depthMeters;
        _clip = clip;
    }

    public float GetDensity(int x, int y, int z)
    {
        if (_sharedSource is not null)
            return _sharedSource.GetDensity(x, y, z);

        if ((uint)x >= (uint)WidthSamples || (uint)z >= (uint)DepthSamples)
            return -1f;
        if (y < 0)
            return 8f;
        if (y >= HeightSamples)
            return -1f;
        if (_clip is TerrainVolumeClip clip && !clip.Contains(x, z))
            return -1f;

        int blockIndex = GetBlockIndex(x, y, z);
        TerrainStorageBlock? block;
        if (_sharedSource is not null)
        {
            _sharedSource.TryGetBlock(new TerrainStorageCoord(
                x / TerrainGrid.StorageBlockSize,
                y / TerrainGrid.StorageBlockSize,
                z / TerrainGrid.StorageBlockSize), out block);
        }
        else
        {
            block = blockIndex >= 0 ? _blocks[blockIndex] : null;
        }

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
        if (_sharedSource is not null)
            return _sharedSource.GetMaterialId(x, y, z, knownSolid);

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
        if (_sharedSource is not null)
            return _sharedSource.GetFlags(x, y, z);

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
        TryGetStorageBlock(
            x / TerrainGrid.StorageBlockSize,
            y / TerrainGrid.StorageBlockSize,
            z / TerrainGrid.StorageBlockSize,
            out TerrainStorageBlock? block);
        return block;
    }

    private bool TryGetStorageBlock(
        int blockX,
        int blockY,
        int blockZ,
        out TerrainStorageBlock? block)
    {
        if (_sharedSource is not null)
            return _sharedSource.TryGetBlock(
                new TerrainStorageCoord(blockX, blockY, blockZ),
                out block);

        int index = GetBlockIndex(
            blockX * TerrainGrid.StorageBlockSize,
            blockY * TerrainGrid.StorageBlockSize,
            blockZ * TerrainGrid.StorageBlockSize);
        if (index < 0)
        {
            block = null;
            return false;
        }

        block = _blocks[index];
        return block is not null;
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
