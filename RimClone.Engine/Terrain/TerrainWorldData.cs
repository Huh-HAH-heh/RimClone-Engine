using System.Numerics;
using System.Threading;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainWorldData
{
    public const int WorldSizeMeters = 4_608;
    public const float WorldHeightMeters = 100f;
    public const float WorldHalfSizeMeters = WorldSizeMeters * 0.5f;

    public const int RegionSizeMeters = TerrainWorldRegion.SizeMeters;
    public const int SamplesPerRegion = (int)(RegionSizeMeters / TerrainGrid.SampleSpacingMeters);
    public const int StorageBlocksPerRegion = SamplesPerRegion / TerrainGrid.StorageBlockSize;

    private readonly TerrainWorldRegion[] _regions;
    private long _version;

    public int WidthSamples { get; }
    public int HeightSamples { get; }
    public int DepthSamples { get; }
    public int WidthCells => WidthSamples - 1;
    public int HeightCells => HeightSamples - 1;
    public int DepthCells => DepthSamples - 1;
    public float WidthMeters => WidthCells * TerrainGrid.SampleSpacingMeters;
    public float DepthMeters => DepthCells * TerrainGrid.SampleSpacingMeters;
    public Vector3 OriginMeters { get; }
    public long Version => Interlocked.Read(ref _version);
    public int RegionCountX { get; }
    public int RegionCountZ { get; }
    public int StoredBlockCount => _regions.Sum(region => region.StoredBlockCount);
    internal TerrainWorldRegion[] Regions => _regions;

    public TerrainStorageStatistics GetStorageStatistics()
    {
        int storedBlocks = 0, densityBlocks = 0, materialBlocks = 0, flagBlocks = 0;
        long densityBytes = 0, materialBytes = 0, flagBytes = 0;

        foreach (TerrainWorldRegion region in _regions)
        foreach (TerrainStorageBlock block in region.StorageBlocks)
        {
            storedBlocks++;
            if (block.HasDensity) densityBlocks++;
            if (block.HasMaterials) materialBlocks++;
            if (block.HasFlags) flagBlocks++;
            densityBytes += block.DensityBytes;
            materialBytes += block.MaterialBytes;
            flagBytes += block.FlagBytes;
        }

        long macroSamples = (long)_regions.Length * TerrainWorldRegion.HeightSampleCount;
        long volumeSamples = (long)WidthSamples * HeightSamples * DepthSamples;
        return new TerrainStorageStatistics(
            WidthSamples, HeightSamples, DepthSamples,
            WidthMeters,
            HeightCells * TerrainGrid.SampleSpacingMeters,
            DepthMeters,
            TerrainWorldRegion.HeightSampleSpacingMeters,
            _regions.Length, macroSamples, macroSamples * sizeof(ushort),
            volumeSamples,
            ((long)WidthSamples + TerrainGrid.StorageBlockSize - 1) / TerrainGrid.StorageBlockSize *
            (((long)HeightSamples + TerrainGrid.StorageBlockSize - 1) / TerrainGrid.StorageBlockSize) *
            (((long)DepthSamples + TerrainGrid.StorageBlockSize - 1) / TerrainGrid.StorageBlockSize),
            volumeSamples * sizeof(short),
            volumeSamples * (sizeof(short) + sizeof(ushort) * 2),
            storedBlocks, densityBlocks, materialBlocks, flagBlocks,
            densityBytes, materialBytes, flagBytes);
    }

    public TerrainWorldData(int widthSamples, int heightSamples, int depthSamples, Vector3 originMeters)
    {
        if (widthSamples < 2 || heightSamples < 2 || depthSamples < 2)
            throw new ArgumentOutOfRangeException(nameof(widthSamples));

        WidthSamples = widthSamples;
        HeightSamples = heightSamples;
        DepthSamples = depthSamples;
        OriginMeters = originMeters;

        RegionCountX = Math.Max(1, (int)MathF.Ceiling(WidthMeters / RegionSizeMeters));
        RegionCountZ = Math.Max(1, (int)MathF.Ceiling(DepthMeters / RegionSizeMeters));
        _regions = new TerrainWorldRegion[RegionCountX * RegionCountZ];

        for (int z = 0; z < RegionCountZ; z++)
        for (int x = 0; x < RegionCountX; x++)
            _regions[x + z * RegionCountX] = new TerrainWorldRegion(x, z);

        TerrainBaseSampler.GenerateSmooth(this);
    }

    public static TerrainWorldData CreateRimClone() =>
        new(
            widthSamples: (int)(WorldSizeMeters / TerrainGrid.SampleSpacingMeters) + 1,
            heightSamples: (int)(WorldHeightMeters / TerrainGrid.SampleSpacingMeters) + 1,
            depthSamples: (int)(WorldSizeMeters / TerrainGrid.SampleSpacingMeters) + 1,
            originMeters: new Vector3(-WorldHalfSizeMeters, 0f, -WorldHalfSizeMeters));

    internal TerrainWorldRegion GetRegion(int regionX, int regionZ) =>
        _regions[regionX + regionZ * RegionCountX];

    public float GetSurfaceHeightMeters(float worldX, float worldZ) =>
        TerrainBaseSampler.GetSurfaceHeightMeters(
            worldX, worldZ, OriginMeters, WidthMeters, DepthMeters, _regions, RegionCountX);

    public TerrainTileSnapshot CaptureTile(
        TerrainChunkCoord tile,
        TerrainVolumeClip? clip = null)
    {
        int tileCountX = (WidthCells + TerrainGrid.RenderTileCells - 1) / TerrainGrid.RenderTileCells;
        int tileCountY = (HeightCells + TerrainGrid.RenderTileCells - 1) / TerrainGrid.RenderTileCells;
        int tileCountZ = (DepthCells + TerrainGrid.RenderTileCells - 1) / TerrainGrid.RenderTileCells;
        if ((uint)tile.X >= (uint)tileCountX ||
            (uint)tile.Y >= (uint)tileCountY ||
            (uint)tile.Z >= (uint)tileCountZ)
            throw new ArgumentOutOfRangeException(nameof(tile));
        if (clip is TerrainVolumeClip bounds && !bounds.IsValid)
            throw new ArgumentOutOfRangeException(nameof(clip));

        int originX = tile.X * TerrainGrid.RenderTileCells;
        int originY = tile.Y * TerrainGrid.RenderTileCells;
        int originZ = tile.Z * TerrainGrid.RenderTileCells;

        int minX = Math.Max(0, originX - TerrainGrid.MesherHalo);
        int minY = Math.Max(0, originY - TerrainGrid.MesherHalo);
        int minZ = Math.Max(0, originZ - TerrainGrid.MesherHalo);
        int maxX = Math.Min(WidthSamples - 1, originX + TerrainGrid.RenderTileCells + TerrainGrid.MesherHalo - 1);
        int maxY = Math.Min(HeightSamples - 1, originY + TerrainGrid.RenderTileCells + TerrainGrid.MesherHalo - 1);
        int maxZ = Math.Min(DepthSamples - 1, originZ + TerrainGrid.RenderTileCells + TerrainGrid.MesherHalo - 1);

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
            TryGetBlock(new TerrainStorageCoord(x, y, z), out TerrainStorageBlock? block);
            int index =
                (x - minBlockX) +
                (y - minBlockY) * blocksX +
                (z - minBlockZ) * blocksX * blocksY;
            blocks[index] = block;
        }

        return new TerrainTileSnapshot(
            WidthSamples, HeightSamples, DepthSamples, OriginMeters, Version,
            minBlockX, minBlockY, minBlockZ, blocksX, blocksY, blocksZ,
            blocks, _regions, RegionCountX, WidthMeters, DepthMeters, clip);
    }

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

        TerrainStorageCoord global = new(blockX, blockY, blockZ);
        SetBlock(global, TerrainStorageBlock.FromData(
            density, materials, flags, Interlocked.Increment(ref _version)));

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
        int changedMinX = int.MaxValue, changedMinY = int.MaxValue, changedMinZ = int.MaxValue;
        int changedMaxX = int.MinValue, changedMaxY = int.MinValue, changedMaxZ = int.MinValue;
        var builders = new Dictionary<TerrainStorageCoord, TerrainStorageBlock.Builder>();

        for (int z = minZ; z <= maxZ; z++)
        for (int y = minY; y <= maxY; y++)
        for (int x = minX; x <= maxX; x++)
        {
            Vector3 p = OriginMeters + new Vector3(x, y, z) * TerrainGrid.SampleSpacingMeters;
            Vector3 delta = p - centerMeters;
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
                TryGetBlock(key, out TerrainStorageBlock? oldBlock);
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
            SetBlock(key, builder.Build(revision));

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
        int changedMinX = int.MaxValue, changedMinY = int.MaxValue, changedMinZ = int.MaxValue;
        int changedMaxX = int.MinValue, changedMaxY = int.MinValue, changedMaxZ = int.MinValue;
        var builders = new Dictionary<TerrainStorageCoord, TerrainStorageBlock.Builder>();

        for (int z = minZ; z <= maxZ; z++)
        for (int y = minY; y <= maxY; y++)
        for (int x = minX; x <= maxX; x++)
        {
            Vector3 p = OriginMeters + new Vector3(x, y, z) * TerrainGrid.SampleSpacingMeters;
            if (Vector3.DistanceSquared(p, centerMeters) > radiusSquared)
                continue;
            if (GetDensity(x, y, z) <= 0f || GetMaterialId(x, y, z) == materialId)
                continue;

            TerrainStorageCoord key = GetStorageCoord(x, y, z);
            if (!builders.TryGetValue(key, out TerrainStorageBlock.Builder? builder))
            {
                TryGetBlock(key, out TerrainStorageBlock? oldBlock);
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
            SetBlock(key, builder.Build(revision));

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
        TryGetBlock(key, out TerrainStorageBlock? oldBlock);
        var builder = new TerrainStorageBlock.Builder(this, key, oldBlock);
        builder.SetFlags(TerrainStorageBlock.GetLocalIndex(x, y, z), flags);
        SetBlock(key, builder.Build(Interlocked.Increment(ref _version)));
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
        if (TryGetBlock(key, out TerrainStorageBlock? block) && block?.Density is not null)
            return block.Density.AsSpan()[TerrainStorageBlock.GetLocalIndex(x, y, z)] /
                TerrainGrid.DensityQuantization;

        return GetBaseDensity(x, y, z);
    }

    internal ushort GetMaterialId(int x, int y, int z)
    {
        if ((uint)x >= (uint)WidthSamples || (uint)z >= (uint)DepthSamples ||
            y < 0 || y >= HeightSamples || GetDensity(x, y, z) <= 0f)
            return 0;

        TerrainStorageCoord key = GetStorageCoord(x, y, z);
        if (TryGetBlock(key, out TerrainStorageBlock? block) && block?.Materials is not null)
            return block.Materials.AsSpan()[TerrainStorageBlock.GetLocalIndex(x, y, z)];

        return TerrainBaseSampler.GetMaterialId(x, y, z, OriginMeters,
            _regions, RegionCountX, WidthMeters, DepthMeters);
    }

    internal ushort GetFlags(int x, int y, int z)
    {
        if ((uint)x >= (uint)WidthSamples ||
            (uint)y >= (uint)HeightSamples ||
            (uint)z >= (uint)DepthSamples)
            return 0;

        TerrainStorageCoord key = GetStorageCoord(x, y, z);
        if (TryGetBlock(key, out TerrainStorageBlock? block) && block?.Flags is not null)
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

        return TerrainBaseSampler.GetDensity(x, y, z, OriginMeters,
            _regions, RegionCountX, WidthMeters, DepthMeters);
    }

    internal ushort GetBaseMaterialId(int x, int y, int z) =>
        GetBaseDensity(x, y, z) > 0f
            ? TerrainBaseSampler.GetMaterialId(x, y, z, OriginMeters,
                _regions, RegionCountX, WidthMeters, DepthMeters)
            : (ushort)0;

    private void GetBrushBounds(
        Vector3 centerMeters, float radiusMeters,
        out int minX, out int minY, out int minZ,
        out int maxX, out int maxY, out int maxZ)
    {
        Vector3 relative = (centerMeters - OriginMeters) / TerrainGrid.SampleSpacingMeters;
        minX = Math.Clamp((int)MathF.Floor(relative.X - radiusMeters / TerrainGrid.SampleSpacingMeters), 0, WidthSamples - 1);
        minY = Math.Clamp((int)MathF.Floor(relative.Y - radiusMeters / TerrainGrid.SampleSpacingMeters), 0, HeightSamples - 1);
        minZ = Math.Clamp((int)MathF.Floor(relative.Z - radiusMeters / TerrainGrid.SampleSpacingMeters), 0, DepthSamples - 1);
        maxX = Math.Clamp((int)MathF.Ceiling(relative.X + radiusMeters / TerrainGrid.SampleSpacingMeters), 0, WidthSamples - 1);
        maxY = Math.Clamp((int)MathF.Ceiling(relative.Y + radiusMeters / TerrainGrid.SampleSpacingMeters), 0, HeightSamples - 1);
        maxZ = Math.Clamp((int)MathF.Ceiling(relative.Z + radiusMeters / TerrainGrid.SampleSpacingMeters), 0, DepthSamples - 1);
    }

    private bool TryGetBlock(TerrainStorageCoord global, out TerrainStorageBlock? block)
    {
        int regionX = Math.Min(global.X / StorageBlocksPerRegion, RegionCountX - 1);
        int regionZ = Math.Min(global.Z / StorageBlocksPerRegion, RegionCountZ - 1);
        if (regionX < 0 || regionZ < 0)
        {
            block = null;
            return false;
        }

        TerrainStorageCoord local = new(
            global.X - regionX * StorageBlocksPerRegion,
            global.Y,
            global.Z - regionZ * StorageBlocksPerRegion);
        return GetRegion(regionX, regionZ).TryGetBlock(local, out block);
    }

    private void SetBlock(TerrainStorageCoord global, TerrainStorageBlock block)
    {
        int regionX = Math.Min(global.X / StorageBlocksPerRegion, RegionCountX - 1);
        int regionZ = Math.Min(global.Z / StorageBlocksPerRegion, RegionCountZ - 1);
        TerrainStorageCoord local = new(
            global.X - regionX * StorageBlocksPerRegion,
            global.Y,
            global.Z - regionZ * StorageBlocksPerRegion);
        GetRegion(regionX, regionZ).SetBlock(local, block);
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
