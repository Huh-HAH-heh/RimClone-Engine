using System.Numerics;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainTileSnapshot
{
    private readonly TerrainStorageBlock?[] _blocks;
    private readonly int _minBlockX, _minBlockY, _minBlockZ;
    private readonly int _blocksX, _blocksY, _blocksZ;
    private readonly TerrainWorldRegion[] _regions;
    private readonly int _regionCountX;
    private readonly float _widthMeters, _depthMeters;
    private readonly TerrainVolumeClip? _clip;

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
        TerrainStorageBlock?[] blocks,
        TerrainWorldRegion[] regions,
        int regionCountX,
        float widthMeters,
        float depthMeters,
        TerrainVolumeClip? clip)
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
        _regions = regions;
        _regionCountX = regionCountX;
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

        TerrainStorageBlock? block = GetBlock(x, y, z);
        if (block?.Density is not null)
            return block.Density.AsSpan()[TerrainStorageBlock.GetLocalIndex(x, y, z)] /
                TerrainGrid.DensityQuantization;

        return TerrainBaseSampler.GetDensity(x, y, z, OriginMeters,
            _regions, _regionCountX, _widthMeters, _depthMeters);
    }

    public ushort GetMaterialId(int x, int y, int z)
    {
        if ((uint)x >= (uint)WidthSamples || (uint)z >= (uint)DepthSamples ||
            y < 0 || y >= HeightSamples || GetDensity(x, y, z) <= 0f)
            return 0;

        TerrainStorageBlock? block = GetBlock(x, y, z);
        if (block?.Materials is not null)
            return block.Materials.AsSpan()[TerrainStorageBlock.GetLocalIndex(x, y, z)];

        return TerrainBaseSampler.GetMaterialId(x, y, z, OriginMeters,
            _regions, _regionCountX, _widthMeters, _depthMeters);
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

        if (_clip is TerrainVolumeClip clip && clip.IsCapSample(x, z))
            flags |= TerrainSurfaceFlags.HorizontalSection;

        return flags;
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

        return _blocks[localX + localY * _blocksX + localZ * _blocksX * _blocksY];
    }
}
