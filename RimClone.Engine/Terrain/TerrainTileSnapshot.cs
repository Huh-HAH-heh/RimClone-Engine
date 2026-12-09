using System.Numerics;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainTileSnapshot
{
    private readonly TerrainStorageBlock?[] _blocks;
    private readonly int _minBlockX;
    private readonly int _minBlockY;
    private readonly int _minBlockZ;
    private readonly int _blocksX;
    private readonly int _blocksY;
    private readonly int _blocksZ;

    public int WidthSamples { get; }
    public int HeightSamples { get; }
    public int DepthSamples { get; }
    public Vector3 OriginMeters { get; }
    public long Version { get; }

    public TerrainTileSnapshot(
        int widthSamples, int heightSamples, int depthSamples,
        Vector3 originMeters, long version,
        int minBlockX, int minBlockY, int minBlockZ,
        int blocksX, int blocksY, int blocksZ,
        TerrainStorageBlock?[] blocks)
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
    }

    public float GetDensity(int x, int y, int z)
    {
        if ((uint)x >= (uint)WidthSamples || (uint)z >= (uint)DepthSamples)
            return -1f;
        if (y < 0)
            return 8f;
        if (y >= HeightSamples)
            return -1f;

        TerrainStorageBlock? block = GetBlock(x, y, z);
        if (block?.Density is not null)
            return block.Density.AsSpan()[TerrainStorageBlock.GetLocalIndex(x, y, z)] /
                TerrainGrid.DensityQuantization;

        return TerrainBaseSampler.GetDensity(x, y, z, OriginMeters);
    }

    public ushort GetMaterialId(int x, int y, int z)
    {
        if ((uint)x >= (uint)WidthSamples || (uint)z >= (uint)DepthSamples ||
            y < 0 || y >= HeightSamples || GetDensity(x, y, z) <= 0f)
            return 0;

        TerrainStorageBlock? block = GetBlock(x, y, z);
        if (block?.Materials is not null)
            return block.Materials.AsSpan()[TerrainStorageBlock.GetLocalIndex(x, y, z)];

        return TerrainBaseSampler.GetMaterialId(x, y, z, OriginMeters);
    }

    public ushort GetFlags(int x, int y, int z)
    {
        if ((uint)x >= (uint)WidthSamples ||
            (uint)y >= (uint)HeightSamples ||
            (uint)z >= (uint)DepthSamples)
            return 0;

        TerrainStorageBlock? block = GetBlock(x, y, z);
        if (block?.Flags is not null)
            return block.Flags.AsSpan()[TerrainStorageBlock.GetLocalIndex(x, y, z)];

        return 0;
    }

    private TerrainStorageBlock? GetBlock(int x, int y, int z)
    {
        int blockX = x / TerrainGrid.StorageBlockSize;
        int blockY = y / TerrainGrid.StorageBlockSize;
        int blockZ = z / TerrainGrid.StorageBlockSize;

        int localX = blockX - _minBlockX;
        int localY = blockY - _minBlockY;
        int localZ = blockZ - _minBlockZ;

        if ((uint)localX >= (uint)_blocksX ||
            (uint)localY >= (uint)_blocksY ||
            (uint)localZ >= (uint)_blocksZ)
            return null;

        int index = localX + localY * _blocksX + localZ * _blocksX * _blocksY;
        return _blocks[index];
    }
}
