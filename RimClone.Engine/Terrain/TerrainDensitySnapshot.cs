using System.Numerics;

namespace RimClone.Engine.Terrain;

/// <summary>
/// Immutable, versioned density/material view for SparseBrick page builds.
/// Storage blocks are copy-on-write; the base-density cache is thread-safe.
/// No mesh, camera, or LOD-selection state is carried into the volume backend.
/// </summary>
internal sealed class TerrainDensitySnapshot : ITerrainDensityView
{
    private readonly Dictionary<TerrainStorageCoord, TerrainStorageBlock> _blocks;
    private readonly TerrainBaseDensityPageCache _baseDensityCache;

    public int WidthSamples { get; }
    public int HeightSamples { get; }
    public int DepthSamples { get; }
    public float WidthMeters { get; }
    public float DepthMeters { get; }
    public Vector3 OriginMeters { get; }
    public long Version { get; }

    public TerrainDensitySnapshot(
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
        WidthSamples = widthSamples;
        HeightSamples = heightSamples;
        DepthSamples = depthSamples;
        OriginMeters = originMeters;
        WidthMeters = widthMeters;
        DepthMeters = depthMeters;
        Version = version;
        _blocks = blocks;
        _baseDensityCache = baseDensityCache;
    }

    public float GetDensity(int x, int y, int z)
    {
        if ((uint)x >= (uint)WidthSamples || (uint)z >= (uint)DepthSamples)
            return -1f;
        if (y < 0)
            return 8f;
        if (y >= HeightSamples)
            return -1f;

        TerrainStorageCoord coordinate = StorageCoordinate(x, y, z);
        int localIndex = TerrainStorageBlock.GetLocalIndex(x, y, z);
        if (_blocks.TryGetValue(coordinate, out TerrainStorageBlock? block) &&
            block.Density is not null)
            return block.Density.AsSpan()[localIndex] /
                   TerrainGrid.DensityQuantization;

        return _baseDensityCache.Get(coordinate).GetDensity(localIndex, x, y, z);
    }

    public ushort GetMaterialId(int x, int y, int z, bool knownSolid)
    {
        if ((uint)x >= (uint)WidthSamples ||
            (uint)y >= (uint)HeightSamples ||
            (uint)z >= (uint)DepthSamples)
            return 0;

        // Material is an attribute field, not an occupancy mask. Air samples in
        // resident SparseBrick pages retain the base material so interpolation
        // cannot blend a valid surface material toward ID 0 at every air/solid
        // boundary. Explicit paint overrides remain attached to solid samples.
        if (knownSolid)
        {
            TerrainStorageCoord coordinate = StorageCoordinate(x, y, z);
            if (_blocks.TryGetValue(coordinate, out TerrainStorageBlock? block) &&
                block.Materials is not null)
                return block.Materials.AsSpan()[TerrainStorageBlock.GetLocalIndex(x, y, z)];
        }

        return TerrainDensitySource.GetMaterialId(
            x, y, z, OriginMeters, WidthMeters, DepthMeters);
    }

    public ushort GetFlags(int x, int y, int z)
    {
        if ((uint)x >= (uint)WidthSamples ||
            (uint)y >= (uint)HeightSamples ||
            (uint)z >= (uint)DepthSamples)
            return 0;

        TerrainStorageCoord coordinate = StorageCoordinate(x, y, z);
        return _blocks.TryGetValue(coordinate, out TerrainStorageBlock? block) &&
               block.Flags is not null
            ? block.Flags.AsSpan()[TerrainStorageBlock.GetLocalIndex(x, y, z)]
            : (ushort)0;
    }

    public bool IntersectsStoredBlocks(in TerrainSourceNodeKey key)
    {
        int size = key.IntervalSize;
        int minX = Math.Max(0, key.X) / TerrainGrid.StorageBlockSize;
        int minY = Math.Max(0, key.Y) / TerrainGrid.StorageBlockSize;
        int minZ = Math.Max(0, key.Z) / TerrainGrid.StorageBlockSize;
        int maxX = Math.Min(WidthSamples - 1, key.X + size) / TerrainGrid.StorageBlockSize;
        int maxY = Math.Min(HeightSamples - 1, key.Y + size) / TerrainGrid.StorageBlockSize;
        int maxZ = Math.Min(DepthSamples - 1, key.Z + size) / TerrainGrid.StorageBlockSize;

        for (int z = minZ; z <= maxZ; z++)
        for (int y = minY; y <= maxY; y++)
        for (int x = minX; x <= maxX; x++)
            if (_blocks.ContainsKey(new TerrainStorageCoord(x, y, z)))
                return true;
        return false;
    }

    private static TerrainStorageCoord StorageCoordinate(int x, int y, int z) =>
        new(
            x / TerrainGrid.StorageBlockSize,
            y / TerrainGrid.StorageBlockSize,
            z / TerrainGrid.StorageBlockSize);
}
