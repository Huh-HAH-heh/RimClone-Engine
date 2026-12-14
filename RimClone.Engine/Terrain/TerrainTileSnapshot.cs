using System.Numerics;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainTileSnapshot : ITerrainDensityView
{
    private readonly TerrainStorageBlock?[] _blocks;
    private readonly TerrainBaseDensityPage?[] _baseDensityPages;
    private readonly TerrainBaseDensityPageCache _baseDensityCache;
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

    public TerrainTileSnapshot(
        int widthSamples, int heightSamples, int depthSamples,
        Vector3 originMeters, long version,
        int minBlockX, int minBlockY, int minBlockZ,
        int blocksX, int blocksY, int blocksZ,
        TerrainStorageBlock?[] blocks,
        float widthMeters,
        float depthMeters,
        TerrainVolumeClip? clip,
        TerrainBaseDensityPageCache baseDensityCache)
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

        if (blockIndex >= 0)
        {
            TerrainBaseDensityPage? page = _baseDensityPages[blockIndex];
            if (page is null)
            {
                page = _baseDensityCache.Get(new TerrainStorageCoord(
                    x / TerrainGrid.StorageBlockSize,
                    y / TerrainGrid.StorageBlockSize,
                    z / TerrainGrid.StorageBlockSize));
                _baseDensityPages[blockIndex] = page;
            }

            return page.GetDensity(localIndex, x, y, z);
        }

        return TerrainDensitySource.GetDensity(x, y, z, OriginMeters, _widthMeters, _depthMeters);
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


    public bool IntersectsStoredBlocks(in TerrainSampleBounds bounds)
    {
        if (bounds.IsEmpty)
            return false;

        int minBlockX = Math.Max(0, bounds.MinX / TerrainGrid.StorageBlockSize);
        int minBlockY = Math.Max(0, bounds.MinY / TerrainGrid.StorageBlockSize);
        int minBlockZ = Math.Max(0, bounds.MinZ / TerrainGrid.StorageBlockSize);
        int maxBlockX = Math.Max(0, bounds.MaxX / TerrainGrid.StorageBlockSize);
        int maxBlockY = Math.Max(0, bounds.MaxY / TerrainGrid.StorageBlockSize);
        int maxBlockZ = Math.Max(0, bounds.MaxZ / TerrainGrid.StorageBlockSize);

        for (int z = minBlockZ; z <= maxBlockZ; z++)
        for (int y = minBlockY; y <= maxBlockY; y++)
        for (int x = minBlockX; x <= maxBlockX; x++)
        {
            int index = GetBlockIndex(
                x * TerrainGrid.StorageBlockSize,
                y * TerrainGrid.StorageBlockSize,
                z * TerrainGrid.StorageBlockSize);
            if (index >= 0 && _blocks[index] is not null)
                return true;
        }

        return false;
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
