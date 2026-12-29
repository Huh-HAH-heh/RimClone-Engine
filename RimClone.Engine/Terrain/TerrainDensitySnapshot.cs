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

        return _baseDensityCache.GetDensity(coordinate, localIndex, x, y, z);
    }

    public ushort GetMaterialId(int x, int y, int z, bool knownSolid) =>
        GetMaterialId(x, y, z, knownSolid, out _);

    public ushort GetMaterialId(
        int x,
        int y,
        int z,
        bool knownSolid,
        out bool projected)
    {
        _ = knownSolid;
        projected = false;
        if ((uint)x >= (uint)WidthSamples ||
            (uint)y >= (uint)HeightSamples ||
            (uint)z >= (uint)DepthSamples)
            return 0;

        ushort material = GetStoredOrSourceMaterialId(x, y, z);
        if (material != 0)
            return material;

        projected = true;
        ushort nearest = FindNearestValidMaterialId(x, y, z);
        return nearest != 0 ? nearest : (ushort)1;
    }

    private ushort GetStoredOrSourceMaterialId(int x, int y, int z)
    {
        TerrainStorageCoord coordinate = StorageCoordinate(x, y, z);
        if (_blocks.TryGetValue(coordinate, out TerrainStorageBlock? block) &&
            block.Materials is not null)
        {
            ushort stored = block.Materials.AsSpan()[TerrainStorageBlock.GetLocalIndex(x, y, z)];
            if (stored != 0)
                return stored;
        }

        return TerrainDensitySource.GetMaterialId(
            x, y, z, OriginMeters, WidthMeters, DepthMeters);
    }

    private ushort FindNearestValidMaterialId(int x, int y, int z)
    {
        const int searchStep = TerrainVolumeBenchSnapshot.SampleStride;
        const int searchRadius = searchStep * 2;
        int centerX = x / searchStep * searchStep;
        int centerY = y / searchStep * searchStep;
        int centerZ = z / searchStep * searchStep;
        ushort bestMaterial = 0;
        float bestSurfaceDistance = float.PositiveInfinity;
        int bestSpatialDistance = int.MaxValue;

        for (int dz = -searchRadius; dz <= searchRadius; dz += searchStep)
        for (int dy = -searchRadius; dy <= searchRadius; dy += searchStep)
        for (int dx = -searchRadius; dx <= searchRadius; dx += searchStep)
        {
            int sampleX = centerX + dx;
            int sampleY = centerY + dy;
            int sampleZ = centerZ + dz;
            if ((uint)sampleX >= (uint)WidthSamples ||
                (uint)sampleY >= (uint)HeightSamples ||
                (uint)sampleZ >= (uint)DepthSamples)
                continue;

            ushort candidate = GetStoredOrSourceMaterialId(sampleX, sampleY, sampleZ);
            if (candidate == 0)
                continue;

            float surfaceDistance = MathF.Abs(GetDensity(sampleX, sampleY, sampleZ));
            int spatialDistance = dx * dx + dy * dy + dz * dz;
            if (surfaceDistance < bestSurfaceDistance ||
                (surfaceDistance == bestSurfaceDistance && spatialDistance < bestSpatialDistance))
            {
                bestMaterial = candidate;
                bestSurfaceDistance = surfaceDistance;
                bestSpatialDistance = spatialDistance;
            }
        }

        return bestMaterial;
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
