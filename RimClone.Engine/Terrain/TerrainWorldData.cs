using System.Numerics;
using System.Threading;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainWorldData
{
    private readonly Dictionary<TerrainStorageCoord, TerrainStorageBlock> _blocks = new();
    private long _version;

    public int WidthSamples { get; }
    public int HeightSamples { get; }
    public int DepthSamples { get; }
    public int WidthCells => WidthSamples - 1;
    public int HeightCells => HeightSamples - 1;
    public int DepthCells => DepthSamples - 1;
    public Vector3 OriginMeters { get; }
    public long Version => Interlocked.Read(ref _version);
    public int StoredBlockCount => _blocks.Count;

    public TerrainWorldData(int widthSamples, int heightSamples, int depthSamples, Vector3 originMeters)
    {
        if (widthSamples < 2 || heightSamples < 2 || depthSamples < 2)
            throw new ArgumentOutOfRangeException(nameof(widthSamples));

        WidthSamples = widthSamples;
        HeightSamples = heightSamples;
        DepthSamples = depthSamples;
        OriginMeters = originMeters;
    }

    public TerrainTileSnapshot CaptureTile(TerrainChunkCoord tile)
    {
        int tileCountX = (WidthCells + TerrainGrid.RenderTileCells - 1) / TerrainGrid.RenderTileCells;
        int tileCountY = (HeightCells + TerrainGrid.RenderTileCells - 1) / TerrainGrid.RenderTileCells;
        int tileCountZ = (DepthCells + TerrainGrid.RenderTileCells - 1) / TerrainGrid.RenderTileCells;
        if ((uint)tile.X >= (uint)tileCountX ||
            (uint)tile.Y >= (uint)tileCountY ||
            (uint)tile.Z >= (uint)tileCountZ)
            throw new ArgumentOutOfRangeException(nameof(tile));

        int originX = tile.X * TerrainGrid.RenderTileCells;
        int originY = tile.Y * TerrainGrid.RenderTileCells;
        int originZ = tile.Z * TerrainGrid.RenderTileCells;

        int minX = Math.Max(0, originX - TerrainGrid.MesherHalo);
        int minY = Math.Max(0, originY - TerrainGrid.MesherHalo);
        int minZ = Math.Max(0, originZ - TerrainGrid.MesherHalo);
        int maxX = Math.Min(WidthSamples - 1, originX + TerrainGrid.RenderTileCells + TerrainGrid.MesherHalo - 1);
        int maxY = Math.Min(HeightSamples - 1, originY + TerrainGrid.RenderTileCells + TerrainGrid.MesherHalo - 1);
        int maxZ = Math.Min(DepthSamples - 1, originZ + TerrainGrid.RenderTileCells + TerrainGrid.MesherHalo - 1);

        if (maxX < minX || maxY < minY || maxZ < minZ)
            return new TerrainTileSnapshot(
                WidthSamples, HeightSamples, DepthSamples, OriginMeters, Version,
                0, 0, 0, 0, 0, 0, []);

        int minBlockX = minX / TerrainGrid.StorageBlockSize;
        int minBlockY = minY / TerrainGrid.StorageBlockSize;
        int minBlockZ = minZ / TerrainGrid.StorageBlockSize;
        int maxBlockX = maxX / TerrainGrid.StorageBlockSize;
        int maxBlockY = maxY / TerrainGrid.StorageBlockSize;
        int maxBlockZ = maxZ / TerrainGrid.StorageBlockSize;

        int blocksX = maxBlockX - minBlockX + 1;
        int blocksY = maxBlockY - minBlockY + 1;
        int blocksZ = maxBlockZ - minBlockZ + 1;
        var blocks = new TerrainStorageBlock?[blocksX * blocksY * blocksZ];

        for (int z = minBlockZ; z <= maxBlockZ; z++)
        for (int y = minBlockY; y <= maxBlockY; y++)
        for (int x = minBlockX; x <= maxBlockX; x++)
        {
            _blocks.TryGetValue(new TerrainStorageCoord(x, y, z), out TerrainStorageBlock? block);
            int index =
                (x - minBlockX) +
                (y - minBlockY) * blocksX +
                (z - minBlockZ) * blocksX * blocksY;
            blocks[index] = block;
        }

        return new TerrainTileSnapshot(
            WidthSamples, HeightSamples, DepthSamples, OriginMeters, Version,
            minBlockX, minBlockY, minBlockZ, blocksX, blocksY, blocksZ, blocks);
    }

    /// <summary>
    /// Imports one dense 16³ page. Empty channels keep using the procedural base
    /// sampler (or zero flags). Arrays use X-fastest, then Y, then Z order.
    /// </summary>
    public TerrainSampleBounds LoadBlock(
        int blockX,
        int blockY,
        int blockZ,
        ReadOnlySpan<short> density,
        ReadOnlySpan<ushort> materials,
        ReadOnlySpan<ushort> flags)
    {
        int blocksX = (WidthSamples + TerrainGrid.StorageBlockSize - 1) / TerrainGrid.StorageBlockSize;
        int blocksY = (HeightSamples + TerrainGrid.StorageBlockSize - 1) / TerrainGrid.StorageBlockSize;
        int blocksZ = (DepthSamples + TerrainGrid.StorageBlockSize - 1) / TerrainGrid.StorageBlockSize;

        if ((uint)blockX >= (uint)blocksX ||
            (uint)blockY >= (uint)blocksY ||
            (uint)blockZ >= (uint)blocksZ)
            throw new ArgumentOutOfRangeException(nameof(blockX));

        TerrainStorageCoord coordinate = new(blockX, blockY, blockZ);
        long revision = Interlocked.Increment(ref _version);
        _blocks[coordinate] = TerrainStorageBlock.FromData(
            density, materials, flags, revision);

        int minX = blockX * TerrainGrid.StorageBlockSize;
        int minY = blockY * TerrainGrid.StorageBlockSize;
        int minZ = blockZ * TerrainGrid.StorageBlockSize;

        return new TerrainSampleBounds(
            minX, minY, minZ,
            Math.Min(minX + TerrainGrid.StorageBlockSize - 1, WidthSamples - 1),
            Math.Min(minY + TerrainGrid.StorageBlockSize - 1, HeightSamples - 1),
            Math.Min(minZ + TerrainGrid.StorageBlockSize - 1, DepthSamples - 1));
    }

    public TerrainSampleBounds CarveSphere(Vector3 centerMeters, float radiusMeters)
    {
        if (!float.IsFinite(radiusMeters) || radiusMeters <= 0f)
            throw new ArgumentOutOfRangeException(nameof(radiusMeters));

        GetBrushBounds(centerMeters, radiusMeters,
            out int minX, out int minY, out int minZ,
            out int maxX, out int maxY, out int maxZ);

        float radiusSquared = radiusMeters * radiusMeters;
        int changedMinX = int.MaxValue;
        int changedMinY = int.MaxValue;
        int changedMinZ = int.MaxValue;
        int changedMaxX = int.MinValue;
        int changedMaxY = int.MinValue;
        int changedMaxZ = int.MinValue;

        var builders = new Dictionary<TerrainStorageCoord, TerrainStorageBlock.Builder>();

        for (int z = minZ; z <= maxZ; z++)
        for (int y = minY; y <= maxY; y++)
        for (int x = minX; x <= maxX; x++)
        {
            Vector3 samplePosition = OriginMeters +
                new Vector3(x, y, z) * TerrainGrid.SampleSpacingMeters;
            Vector3 delta = samplePosition - centerMeters;
            float distanceSquared = delta.LengthSquared();
            if (distanceSquared > radiusSquared)
                continue;

            float currentDensity = GetDensity(x, y, z);
            float carvedDensity = MathF.Min(currentDensity, MathF.Sqrt(distanceSquared) - radiusMeters);
            if (MathF.Abs(carvedDensity - currentDensity) < 1e-5f)
                continue;

            TerrainStorageCoord key = GetStorageCoord(x, y, z);
            if (!builders.TryGetValue(key, out TerrainStorageBlock.Builder? builder))
            {
                _blocks.TryGetValue(key, out TerrainStorageBlock? oldBlock);
                builder = new TerrainStorageBlock.Builder(this, key, oldBlock);
                builders.Add(key, builder);
            }

            builder.SetDensity(TerrainStorageBlock.GetLocalIndex(x, y, z), QuantizeDensity(carvedDensity));

            changedMinX = Math.Min(changedMinX, x);
            changedMinY = Math.Min(changedMinY, y);
            changedMinZ = Math.Min(changedMinZ, z);
            changedMaxX = Math.Max(changedMaxX, x);
            changedMaxY = Math.Max(changedMaxY, y);
            changedMaxZ = Math.Max(changedMaxZ, z);
        }

        if (builders.Count == 0)
            return TerrainSampleBounds.Empty;

        long revision = Interlocked.Increment(ref _version);
        foreach ((TerrainStorageCoord key, TerrainStorageBlock.Builder builder) in builders)
            _blocks[key] = builder.Build(revision);

        return new TerrainSampleBounds(
            changedMinX, changedMinY, changedMinZ,
            changedMaxX, changedMaxY, changedMaxZ);
    }

    public TerrainSampleBounds PaintSphere(Vector3 centerMeters, float radiusMeters, ushort materialId)
    {
        if (!float.IsFinite(radiusMeters) || radiusMeters <= 0f)
            throw new ArgumentOutOfRangeException(nameof(radiusMeters));
        if (materialId == 0)
            throw new ArgumentOutOfRangeException(nameof(materialId));

        GetBrushBounds(centerMeters, radiusMeters,
            out int minX, out int minY, out int minZ,
            out int maxX, out int maxY, out int maxZ);

        float radiusSquared = radiusMeters * radiusMeters;
        int changedMinX = int.MaxValue;
        int changedMinY = int.MaxValue;
        int changedMinZ = int.MaxValue;
        int changedMaxX = int.MinValue;
        int changedMaxY = int.MinValue;
        int changedMaxZ = int.MinValue;

        var builders = new Dictionary<TerrainStorageCoord, TerrainStorageBlock.Builder>();

        for (int z = minZ; z <= maxZ; z++)
        for (int y = minY; y <= maxY; y++)
        for (int x = minX; x <= maxX; x++)
        {
            Vector3 samplePosition = OriginMeters +
                new Vector3(x, y, z) * TerrainGrid.SampleSpacingMeters;
            if (Vector3.DistanceSquared(samplePosition, centerMeters) > radiusSquared)
                continue;

            if (GetDensity(x, y, z) <= 0f || GetMaterialId(x, y, z) == materialId)
                continue;

            TerrainStorageCoord key = GetStorageCoord(x, y, z);
            if (!builders.TryGetValue(key, out TerrainStorageBlock.Builder? builder))
            {
                _blocks.TryGetValue(key, out TerrainStorageBlock? oldBlock);
                builder = new TerrainStorageBlock.Builder(this, key, oldBlock);
                builders.Add(key, builder);
            }

            builder.SetMaterial(TerrainStorageBlock.GetLocalIndex(x, y, z), materialId);

            changedMinX = Math.Min(changedMinX, x);
            changedMinY = Math.Min(changedMinY, y);
            changedMinZ = Math.Min(changedMinZ, z);
            changedMaxX = Math.Max(changedMaxX, x);
            changedMaxY = Math.Max(changedMaxY, y);
            changedMaxZ = Math.Max(changedMaxZ, z);
        }

        if (builders.Count == 0)
            return TerrainSampleBounds.Empty;

        long revision = Interlocked.Increment(ref _version);
        foreach ((TerrainStorageCoord key, TerrainStorageBlock.Builder builder) in builders)
            _blocks[key] = builder.Build(revision);

        return new TerrainSampleBounds(
            changedMinX, changedMinY, changedMinZ,
            changedMaxX, changedMaxY, changedMaxZ);
    }

    public TerrainSampleBounds SetFlags(int x, int y, int z, ushort flags)
    {
        if ((uint)x >= (uint)WidthSamples ||
            (uint)y >= (uint)HeightSamples ||
            (uint)z >= (uint)DepthSamples)
            throw new ArgumentOutOfRangeException(nameof(x));

        if (GetFlags(x, y, z) == flags)
            return TerrainSampleBounds.Empty;

        TerrainStorageCoord key = GetStorageCoord(x, y, z);
        _blocks.TryGetValue(key, out TerrainStorageBlock? oldBlock);
        var builder = new TerrainStorageBlock.Builder(this, key, oldBlock);
        builder.SetFlags(TerrainStorageBlock.GetLocalIndex(x, y, z), flags);
        long revision = Interlocked.Increment(ref _version);
        _blocks[key] = builder.Build(revision);

        return new TerrainSampleBounds(x, y, z, x, y, z);
    }

    internal float GetDensity(int x, int y, int z)
    {
        if ((uint)x >= (uint)WidthSamples || (uint)z >= (uint)DepthSamples)
            return -1f;
        if (y < 0)
            return 8f;
        if (y >= HeightSamples)
            return -1f;

        TerrainStorageCoord key = GetStorageCoord(x, y, z);
        if (_blocks.TryGetValue(key, out TerrainStorageBlock? block) && block.Density is not null)
        {
            return block.Density.AsSpan()[TerrainStorageBlock.GetLocalIndex(x, y, z)] /
                TerrainGrid.DensityQuantization;
        }

        return GetBaseDensity(x, y, z);
    }

    internal ushort GetMaterialId(int x, int y, int z)
    {
        if ((uint)x >= (uint)WidthSamples || (uint)z >= (uint)DepthSamples ||
            y < 0 || y >= HeightSamples || GetDensity(x, y, z) <= 0f)
            return 0;

        TerrainStorageCoord key = GetStorageCoord(x, y, z);
        if (_blocks.TryGetValue(key, out TerrainStorageBlock? block) && block.Materials is not null)
            return block.Materials.AsSpan()[TerrainStorageBlock.GetLocalIndex(x, y, z)];

        return TerrainBaseSampler.GetMaterialId(x, y, z, OriginMeters);
    }

    internal ushort GetFlags(int x, int y, int z)
    {
        if ((uint)x >= (uint)WidthSamples ||
            (uint)y >= (uint)HeightSamples ||
            (uint)z >= (uint)DepthSamples)
            return 0;

        TerrainStorageCoord key = GetStorageCoord(x, y, z);
        if (_blocks.TryGetValue(key, out TerrainStorageBlock? block) && block.Flags is not null)
            return block.Flags.AsSpan()[TerrainStorageBlock.GetLocalIndex(x, y, z)];

        return 0;
    }

    internal float GetBaseDensity(int x, int y, int z)
    {
        if ((uint)x >= (uint)WidthSamples || (uint)z >= (uint)DepthSamples)
            return -1f;
        if (y < 0)
            return 8f;
        if (y >= HeightSamples)
            return -1f;

        return TerrainBaseSampler.GetDensity(x, y, z, OriginMeters);
    }

    internal ushort GetBaseMaterialId(int x, int y, int z) =>
        GetBaseDensity(x, y, z) > 0f
            ? TerrainBaseSampler.GetMaterialId(x, y, z, OriginMeters)
            : (ushort)0;

    private void GetBrushBounds(
        Vector3 centerMeters,
        float radiusMeters,
        out int minX,
        out int minY,
        out int minZ,
        out int maxX,
        out int maxY,
        out int maxZ)
    {
        Vector3 relative = (centerMeters - OriginMeters) / TerrainGrid.SampleSpacingMeters;
        minX = Math.Clamp((int)MathF.Floor(relative.X - radiusMeters / TerrainGrid.SampleSpacingMeters), 0, WidthSamples - 1);
        minY = Math.Clamp((int)MathF.Floor(relative.Y - radiusMeters / TerrainGrid.SampleSpacingMeters), 0, HeightSamples - 1);
        minZ = Math.Clamp((int)MathF.Floor(relative.Z - radiusMeters / TerrainGrid.SampleSpacingMeters), 0, DepthSamples - 1);
        maxX = Math.Clamp((int)MathF.Ceiling(relative.X + radiusMeters / TerrainGrid.SampleSpacingMeters), 0, WidthSamples - 1);
        maxY = Math.Clamp((int)MathF.Ceiling(relative.Y + radiusMeters / TerrainGrid.SampleSpacingMeters), 0, HeightSamples - 1);
        maxZ = Math.Clamp((int)MathF.Ceiling(relative.Z + radiusMeters / TerrainGrid.SampleSpacingMeters), 0, DepthSamples - 1);
    }

    private static TerrainStorageCoord GetStorageCoord(int x, int y, int z) =>
        new(
            x / TerrainGrid.StorageBlockSize,
            y / TerrainGrid.StorageBlockSize,
            z / TerrainGrid.StorageBlockSize);

    internal static short QuantizeDensity(float value) =>
        (short)Math.Clamp(
            (int)MathF.Round(value * TerrainGrid.DensityQuantization),
            short.MinValue,
            short.MaxValue);
}
