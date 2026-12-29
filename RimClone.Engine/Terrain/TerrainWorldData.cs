using System.Numerics;
using System.Threading;

namespace RimClone.Engine.Terrain;

/// <summary>
/// The only authoritative world field. Explicit 16³ blocks are keyed in
/// global X/Y/Z coordinates; unallocated samples resolve through the same
/// deterministic 3D density function.
/// </summary>
internal sealed partial class TerrainWorldData : ITerrainDensityView
{
    public const int WorldSizeMeters = 4_608;
    public const float WorldHeightMeters = 100f;
    public const float WorldHalfSizeMeters = WorldSizeMeters * 0.5f;

    private readonly Dictionary<TerrainStorageCoord, TerrainStorageBlock> _blocks = new();
    private TerrainWorldData? _editForkBase;
    private readonly Dictionary<TerrainChunkColumnCoord, ulong> _editedVerticalTileMasks = new();
    private readonly TerrainBaseDensityPageCache _baseDensityCache;
    private HashSet<TerrainSourceNodeKey>? _storedNodeIndex;
    private TerrainLodSelectionSnapshot? _lodSelectionSnapshot;
    private TerrainDensitySnapshot? _densitySnapshot;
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
    public int StoredBlockCount => _blocks.Count;
    internal int EditedStorageBlockCount => _editForkBase is null ? 0 : _blocks.Count;
    public TerrainBaseDensityCacheStatistics BaseDensityCacheStatistics =>
        _baseDensityCache.GetStatistics();

    public TerrainStorageStatistics GetStorageStatistics()
    {
        int densityBlocks = 0, materialBlocks = 0, flagBlocks = 0;
        long densityBytes = 0, materialBytes = 0, flagBytes = 0;

        foreach (TerrainStorageBlock block in _blocks.Values)
        {
            if (block.HasDensity) densityBlocks++;
            if (block.HasMaterials) materialBlocks++;
            if (block.HasFlags) flagBlocks++;
            densityBytes += block.DensityBytes;
            materialBytes += block.MaterialBytes;
            flagBytes += block.FlagBytes;
        }

        long volumeSamples = (long)WidthSamples * HeightSamples * DepthSamples;
        long blocksX = ((long)WidthSamples + TerrainGrid.StorageBlockSize - 1) / TerrainGrid.StorageBlockSize;
        long blocksY = ((long)HeightSamples + TerrainGrid.StorageBlockSize - 1) / TerrainGrid.StorageBlockSize;
        long blocksZ = ((long)DepthSamples + TerrainGrid.StorageBlockSize - 1) / TerrainGrid.StorageBlockSize;

        return new TerrainStorageStatistics(
            WidthSamples, HeightSamples, DepthSamples,
            WidthMeters, HeightCells * TerrainGrid.SampleSpacingMeters, DepthMeters,
            volumeSamples, blocksX * blocksY * blocksZ,
            volumeSamples * sizeof(short),
            volumeSamples * (sizeof(short) + sizeof(ushort) * 2),
            _blocks.Count, densityBlocks, materialBlocks, flagBlocks,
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
        _baseDensityCache = new TerrainBaseDensityPageCache(this);
    }

    public static TerrainWorldData CreateDefault() =>
        new(
            widthSamples: (int)(WorldSizeMeters / TerrainGrid.SampleSpacingMeters) + 1,
            heightSamples: (int)(WorldHeightMeters / TerrainGrid.SampleSpacingMeters) + 1,
            depthSamples: (int)(WorldSizeMeters / TerrainGrid.SampleSpacingMeters) + 1,
            originMeters: new Vector3(-WorldHalfSizeMeters, 0f, -WorldHalfSizeMeters));

    internal TerrainVerticalTileSelection GetProceduralVerticalTileSelection(
        int tileX, int tileZ, int tileCountY)
    {
        if (tileCountY <= 0)
            return default;
        if (tileCountY > 64)
            return new TerrainVerticalTileSelection(ulong.MaxValue, 0);

        int tileCountX = (WidthCells + TerrainGrid.RenderTileCells - 1) / TerrainGrid.RenderTileCells;
        int tileCountZ = (DepthCells + TerrainGrid.RenderTileCells - 1) / TerrainGrid.RenderTileCells;
        if ((uint)tileX >= (uint)tileCountX || (uint)tileZ >= (uint)tileCountZ)
            return default;

        int minSampleX = tileX * TerrainGrid.RenderTileCells;
        int minSampleZ = tileZ * TerrainGrid.RenderTileCells;
        int maxSampleX = Math.Min(minSampleX + TerrainGrid.RenderTileCells, WidthCells);
        int maxSampleZ = Math.Min(minSampleZ + TerrainGrid.RenderTileCells, DepthCells);

        // The 2 m probe spacing estimates the local surface envelope without
        // evaluating every sample in an 8 m horizontal tile.
        // The safety margin covers interpolation between probes; AddRange adds
        // the independent two-sample (2 m) mesher halo at vertical tile boundaries.
        const int ProbeIntervals = 4;
        const float SurfaceSafetyMarginMeters = 1.6f;
        float minHeight = float.PositiveInfinity;
        float maxHeight = float.NegativeInfinity;
        float preferredHeight = 0f;
        for (int iz = 0; iz <= ProbeIntervals; iz++)
        {
            int sampleZ = minSampleZ + (maxSampleZ - minSampleZ) * iz / ProbeIntervals;
            float z = sampleZ * TerrainGrid.SampleSpacingMeters;
            for (int ix = 0; ix <= ProbeIntervals; ix++)
            {
                int sampleX = minSampleX + (maxSampleX - minSampleX) * ix / ProbeIntervals;
                float x = sampleX * TerrainGrid.SampleSpacingMeters;
                float height = TerrainLandform.EvaluateBaseSolidDistance(x, 0f, z, WidthMeters, DepthMeters);
                minHeight = Math.Min(minHeight, height);
                maxHeight = Math.Max(maxHeight, height);
                if (ix == ProbeIntervals / 2 && iz == ProbeIntervals / 2)
                    preferredHeight = height;
            }
        }

        float tileHeightMeters = TerrainGrid.RenderTileCells * TerrainGrid.SampleSpacingMeters;
        int preferredTileY = Math.Clamp(
            (int)MathF.Floor(preferredHeight / tileHeightMeters), 0, tileCountY - 1);

        ulong mask = TerrainVerticalTileMask.AddRange(
            0UL,
            minHeight - SurfaceSafetyMarginMeters,
            maxHeight + SurfaceSafetyMarginMeters,
            tileCountY);

        float horizontalHalo = TerrainGrid.MesherHalo * TerrainGrid.SampleSpacingMeters;
        float minX = minSampleX * TerrainGrid.SampleSpacingMeters - horizontalHalo;
        float minZ = minSampleZ * TerrainGrid.SampleSpacingMeters - horizontalHalo;
        float maxX = maxSampleX * TerrainGrid.SampleSpacingMeters + horizontalHalo;
        float maxZ = maxSampleZ * TerrainGrid.SampleSpacingMeters + horizontalHalo;
        float centerX = WidthMeters * 0.5f;
        float centerZ = DepthMeters * 0.5f;

        mask = TerrainCaveField.AddPotentialVerticalTiles(
            mask, minX, minZ, maxX, maxZ, centerX, centerZ, tileCountY);
        mask = TerrainDensitySource.AddPotentialCliffVerticalTiles(
            mask, minX, minZ, maxX, maxZ, centerX, centerZ, tileCountY);

        return new TerrainVerticalTileSelection(mask, preferredTileY);
    }

    internal ulong GetEditedVerticalTileMask(int tileX, int tileZ) =>
        _editedVerticalTileMasks.TryGetValue(new TerrainChunkColumnCoord(tileX, tileZ), out ulong mask)
            ? mask
            : 0UL;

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
        int maxX = Math.Min(WidthSamples - 1, originX + TerrainGrid.RenderTileCells + TerrainGrid.MesherHalo);
        int maxY = Math.Min(HeightSamples - 1, originY + TerrainGrid.RenderTileCells + TerrainGrid.MesherHalo);
        int maxZ = Math.Min(DepthSamples - 1, originZ + TerrainGrid.RenderTileCells + TerrainGrid.MesherHalo);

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
            minBlockX, minBlockY, minBlockZ, blocksX, blocksY, blocksZ,
            blocks, WidthMeters, DepthMeters, clip, _baseDensityCache,
            GetStoredNodeIndex());
    }

    /// <summary>
    /// Captures a variable-resolution Transvoxel node from the same immutable sparse
    /// source pages as ordinary tiles. The halo scales with the node stride so regular
    /// gradients and fine transition-face samples can read across the complete boundary.
    /// </summary>
    internal TerrainTileSnapshot CaptureLodChunk(TerrainLodNodeKey node, int chunkCells)
    {
        if (node.Lod < 0 || node.Lod > 8 || chunkCells < 4)
            throw new ArgumentOutOfRangeException(nameof(node));

        int step = 1 << node.Lod;
        int size = checked(chunkCells * step);
        int originX = checked(node.X * size);
        int originY = checked(node.Y * size);
        int originZ = checked(node.Z * size);
        int halo = checked(step * 2);

        if (originX < 0 || originY < 0 || originZ < 0 ||
            originX >= WidthCells || originY >= HeightCells || originZ >= DepthCells)
            throw new ArgumentOutOfRangeException(nameof(node));

        return CaptureRegion(
            originX - halo,
            originY - halo,
            originZ - halo,
            originX + size + halo,
            originY + size + halo,
            originZ + size + halo);
    }

    private TerrainTileSnapshot CaptureRegion(
        int requestedMinX,
        int requestedMinY,
        int requestedMinZ,
        int requestedMaxX,
        int requestedMaxY,
        int requestedMaxZ)
    {
        int minX = Math.Clamp(requestedMinX, 0, WidthSamples - 1);
        int minY = Math.Clamp(requestedMinY, 0, HeightSamples - 1);
        int minZ = Math.Clamp(requestedMinZ, 0, DepthSamples - 1);
        int maxX = Math.Clamp(requestedMaxX, 0, WidthSamples - 1);
        int maxY = Math.Clamp(requestedMaxY, 0, HeightSamples - 1);
        int maxZ = Math.Clamp(requestedMaxZ, 0, DepthSamples - 1);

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
            minBlockX, minBlockY, minBlockZ, blocksX, blocksY, blocksZ,
            blocks, WidthMeters, DepthMeters, null, _baseDensityCache,
            GetStoredNodeIndex());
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

        return GetCachedBaseDensity(x, y, z);
    }

    internal ushort GetMaterialId(int x, int y, int z) =>
        GetMaterialId(x, y, z, GetDensity(x, y, z) > 0f);

    internal ushort GetMaterialId(int x, int y, int z, bool knownSolid)
    {
        _ = knownSolid; // MaterialId is an attribute field, not an occupancy mask.
        if ((uint)x >= (uint)WidthSamples ||
            (uint)z >= (uint)DepthSamples ||
            (uint)y >= (uint)HeightSamples)
            return 0;

        TerrainStorageCoord key = GetStorageCoord(x, y, z);
        if (TryGetBlock(key, out TerrainStorageBlock? block) && block?.Materials is not null)
        {
            ushort stored = block.Materials.AsSpan()[TerrainStorageBlock.GetLocalIndex(x, y, z)];
            if (stored != 0)
                return stored;
        }

        ushort sourceMaterial = TerrainDensitySource.GetMaterialId(
            x, y, z, OriginMeters, WidthMeters, DepthMeters);
        return sourceMaterial != 0 ? sourceMaterial : FindNearestBaseMaterialId(x, y, z);
    }

    private ushort FindNearestBaseMaterialId(int x, int y, int z)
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

            ushort candidate = TerrainDensitySource.GetMaterialId(
                sampleX, sampleY, sampleZ, OriginMeters, WidthMeters, DepthMeters);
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

        return bestMaterial != 0 ? bestMaterial : (ushort)1;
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

        return TerrainDensitySource.GetDensity(x, y, z, OriginMeters, WidthMeters, DepthMeters);
    }

    internal ushort GetBaseMaterialId(int x, int y, int z) =>
        (uint)x < (uint)WidthSamples &&
        (uint)y < (uint)HeightSamples &&
        (uint)z < (uint)DepthSamples
            ? TerrainDensitySource.GetMaterialId(x, y, z, OriginMeters, WidthMeters, DepthMeters)
            : (ushort)0;

    private float GetCachedBaseDensity(int x, int y, int z)
    {
        if ((uint)x >= (uint)WidthSamples || (uint)z >= (uint)DepthSamples)
            return -1f;
        if (y < 0)
            return 8f;
        if (y >= HeightSamples)
            return -1f;

        TerrainStorageCoord coordinate = GetStorageCoord(x, y, z);
        return _baseDensityCache.GetDensity(
            coordinate,
            TerrainStorageBlock.GetLocalIndex(x, y, z),
            x, y, z);
    }

    /// <summary>
    /// Captures the immutable source consumed by SparseBrick page generation.
    /// This snapshot deliberately contains no mesh-LOD selection state.
    /// </summary>
    internal TerrainDensitySnapshot CaptureDensitySnapshot()
    {
        if (_densitySnapshot is TerrainDensitySnapshot cached &&
            cached.Version == Version)
            return cached;

        _densitySnapshot = new TerrainDensitySnapshot(
            WidthSamples,
            HeightSamples,
            DepthSamples,
            OriginMeters,
            WidthMeters,
            DepthMeters,
            Version,
            new Dictionary<TerrainStorageCoord, TerrainStorageBlock>(_blocks),
            _baseDensityCache);
        return _densitySnapshot;
    }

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


    /// <summary>
    /// Captures a stable, read-only source view for the background LOD selector.
    /// The snapshot is reused until a terrain block is replaced.
    /// </summary>
    internal TerrainLodSelectionSnapshot CaptureLodSelectionSnapshot()
    {
        if (_lodSelectionSnapshot is TerrainLodSelectionSnapshot cached &&
            cached.Version == Version)
            return cached;

        var blocks = new Dictionary<TerrainStorageCoord, TerrainStorageBlock>(_blocks);
        _lodSelectionSnapshot = new TerrainLodSelectionSnapshot(
            WidthSamples,
            HeightSamples,
            DepthSamples,
            OriginMeters,
            WidthMeters,
            DepthMeters,
            Version,
            blocks,
            _baseDensityCache);
        return _lodSelectionSnapshot;
    }

    internal bool IntersectsStoredBlocks(in TerrainSampleBounds bounds)
    {
        if (bounds.IsEmpty)
            return false;

        int minBlockX = bounds.MinX / TerrainGrid.StorageBlockSize;
        int minBlockY = bounds.MinY / TerrainGrid.StorageBlockSize;
        int minBlockZ = bounds.MinZ / TerrainGrid.StorageBlockSize;
        int maxBlockX = bounds.MaxX / TerrainGrid.StorageBlockSize;
        int maxBlockY = bounds.MaxY / TerrainGrid.StorageBlockSize;
        int maxBlockZ = bounds.MaxZ / TerrainGrid.StorageBlockSize;

        for (int z = minBlockZ; z <= maxBlockZ; z++)
        for (int y = minBlockY; y <= maxBlockY; y++)
        for (int x = minBlockX; x <= maxBlockX; x++)
            if (_blocks.ContainsKey(new TerrainStorageCoord(x, y, z)))
                return true;

        return false;
    }

    private bool IntersectsStoredBlocks(
        in TerrainLodNodeKey node,
        int chunkCells)
    {
        int level = Math.Max(4, BitOperations.Log2((uint)chunkCells) + node.Lod);
        int indexSize = 1 << level;
        int size = checked(chunkCells << node.Lod);
        int originX = node.X * size / indexSize * indexSize;
        int originY = node.Y * size / indexSize * indexSize;
        int originZ = node.Z * size / indexSize * indexSize;
        HashSet<TerrainSourceNodeKey> index = GetStoredNodeIndex();

        // A stride-scaled mesher halo can read an edited page just across a node
        // face/edge/corner. Check the 26 adjacent index nodes as well as the owner.
        for (int z = -1; z <= 1; z++)
        for (int y = -1; y <= 1; y++)
        for (int x = -1; x <= 1; x++)
        {
            var key = new TerrainSourceNodeKey(
                originX + x * indexSize,
                originY + y * indexSize,
                originZ + z * indexSize,
                (byte)level);
            if (index.Contains(key))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Prevent camera LOD from collapsing authored features or edited density pages.
    /// The result is a hard maximum LOD (0 = 1 m source resolution).
    /// </summary>
    internal int GetMaximumAllowedLod(
        in TerrainLodNodeKey node,
        int chunkCells,
        int requestedMaximum)
    {
        TerrainSampleBounds bounds = node.Bounds(chunkCells);
        if (IntersectsStoredBlocks(node, chunkCells))
            return 0;

        float spacing = TerrainGrid.SampleSpacingMeters;
        float minX = bounds.MinX * spacing;
        float minY = bounds.MinY * spacing;
        float minZ = bounds.MinZ * spacing;
        float maxX = bounds.MaxX * spacing;
        float maxY = bounds.MaxY * spacing;
        float maxZ = bounds.MaxZ * spacing;
        float centerX = WidthMeters * 0.5f;
        float centerZ = DepthMeters * 0.5f;

        if (TerrainCaveField.IntersectsPotentialCave(
                minX, minY, minZ, maxX, maxY, maxZ, centerX, centerZ) ||
            TerrainDensitySource.IntersectsPotentialCliff(
                minX, minY, minZ, maxX, maxY, maxZ, centerX, centerZ))
            return 0;

        return requestedMaximum;
    }

    /// <summary>
    /// Prevent camera LOD from collapsing authored features or edited density pages.
    /// The result is a hard maximum LOD (0 = 1 m source resolution).
    /// </summary>
    internal int GetMaximumAllowedLod(in TerrainSampleBounds bounds, int requestedMaximum)
    {
        if (bounds.IsEmpty)
            return requestedMaximum;

        TerrainSampleBounds featureBounds = bounds.Expand(TerrainGrid.MesherHalo);
        if (IntersectsStoredBlocks(featureBounds))
            return 0;

        float spacing = TerrainGrid.SampleSpacingMeters;
        float minX = bounds.MinX * spacing;
        float minY = bounds.MinY * spacing;
        float minZ = bounds.MinZ * spacing;
        float maxX = bounds.MaxX * spacing;
        float maxY = bounds.MaxY * spacing;
        float maxZ = bounds.MaxZ * spacing;
        float centerX = WidthMeters * 0.5f;
        float centerZ = DepthMeters * 0.5f;

        if (TerrainCaveField.IntersectsPotentialCave(
                minX, minY, minZ, maxX, maxY, maxZ, centerX, centerZ) ||
            TerrainDensitySource.IntersectsPotentialCliff(
                minX, minY, minZ, maxX, maxY, maxZ, centerX, centerZ))
            return 0;

        return requestedMaximum;
    }

    float ITerrainDensityView.GetDensity(int x, int y, int z) =>
        GetDensity(x, y, z);

    ushort ITerrainDensityView.GetMaterialId(int x, int y, int z, bool knownSolid) =>
        GetMaterialId(x, y, z, knownSolid);

    ushort ITerrainDensityView.GetFlags(int x, int y, int z) =>
        GetFlags(x, y, z);

    bool ITerrainDensityView.IntersectsStoredBlocks(in TerrainSourceNodeKey key) =>
        IntersectsStoredBlocks(key);

    private bool IntersectsStoredBlocks(in TerrainSourceNodeKey key)
    {
        int indexLevel = Math.Max((int)key.Level, 4);
        int indexSize = 1 << indexLevel;
        var indexKey = new TerrainSourceNodeKey(
            key.X / indexSize * indexSize,
            key.Y / indexSize * indexSize,
            key.Z / indexSize * indexSize,
            (byte)indexLevel);
        return GetStoredNodeIndex().Contains(indexKey);
    }

    // Immutable after publication; mesh captures reuse the selector snapshot's
    // index when it has already been built on the background worker.
    private HashSet<TerrainSourceNodeKey> GetStoredNodeIndex()
    {
        if (_lodSelectionSnapshot is TerrainLodSelectionSnapshot selectionSnapshot &&
            selectionSnapshot.Version == Version)
        {
            _storedNodeIndex = selectionSnapshot.GetStoredNodeIndex();
            return _storedNodeIndex;
        }

        if (_storedNodeIndex is not null)
            return _storedNodeIndex;

        int worldSpan = Math.Max(
            WidthSamples - 1,
            Math.Max(HeightSamples - 1, DepthSamples - 1));
        int maxLevel = 0;
        int rootSize = 1;
        while (rootSize < worldSpan)
        {
            rootSize <<= 1;
            maxLevel++;
        }
        // LOD nodes use 32 source cells with up to eight dyadic levels (level 13).
        // Retain those ancestors even for small synthetic/test worlds so coarse roots
        // still discover edited pages in their volume.
        maxLevel = Math.Max(maxLevel, 13);

        var index = new HashSet<TerrainSourceNodeKey>(_blocks.Count * 16);
        foreach (TerrainStorageCoord block in _blocks.Keys)
        {
            int x = block.X * TerrainGrid.StorageBlockSize;
            int y = block.Y * TerrainGrid.StorageBlockSize;
            int z = block.Z * TerrainGrid.StorageBlockSize;

            for (int level = 4; level <= maxLevel; level++)
            {
                int size = 1 << level;
                int baseX = x / size * size;
                int baseY = y / size * size;
                int baseZ = z / size * size;
                int xVariants = x > 0 && x % size == 0 ? 2 : 1;
                int yVariants = y > 0 && y % size == 0 ? 2 : 1;
                int zVariants = z > 0 && z % size == 0 ? 2 : 1;

                // Include nodes whose high corner lies on the first sample
                // of this edited page. Their trilinear probes read that corner.
                for (int zs = 0; zs < zVariants; zs++)
                for (int ys = 0; ys < yVariants; ys++)
                for (int xs = 0; xs < xVariants; xs++)
                    index.Add(new TerrainSourceNodeKey(
                        baseX - xs * size,
                        baseY - ys * size,
                        baseZ - zs * size,
                        (byte)level));
            }
        }

        _storedNodeIndex = index;
        return index;
    }

    private bool TryGetBlock(TerrainStorageCoord global, out TerrainStorageBlock? block)
    {
        if (_blocks.TryGetValue(global, out block))
            return true;
        if (_editForkBase is not null)
            return _editForkBase.TryGetBlock(global, out block);
        block = null;
        return false;
    }

    private void SetBlock(TerrainStorageCoord global, TerrainStorageBlock block)
    {
        _blocks[global] = block;
        _lodSelectionSnapshot = null;
        _densitySnapshot = null;
        _storedNodeIndex = null;
        IndexEditedBlock(global);
    }

    private void IndexEditedBlock(TerrainStorageCoord block)
    {
        int tileCountX = (WidthCells + TerrainGrid.RenderTileCells - 1) / TerrainGrid.RenderTileCells;
        int tileCountY = (HeightCells + TerrainGrid.RenderTileCells - 1) / TerrainGrid.RenderTileCells;
        int tileCountZ = (DepthCells + TerrainGrid.RenderTileCells - 1) / TerrainGrid.RenderTileCells;

        int pageMinX = block.X * TerrainGrid.StorageBlockSize;
        int pageMinY = block.Y * TerrainGrid.StorageBlockSize;
        int pageMinZ = block.Z * TerrainGrid.StorageBlockSize;
        int pageMaxX = Math.Min(pageMinX + TerrainGrid.StorageBlockSize - 1, WidthCells);
        int pageMaxY = Math.Min(pageMinY + TerrainGrid.StorageBlockSize - 1, HeightCells);
        int pageMaxZ = Math.Min(pageMinZ + TerrainGrid.StorageBlockSize - 1, DepthCells);
        int halo = TerrainGrid.MesherHalo;
        int tileCells = TerrainGrid.RenderTileCells;

        // One 16 m storage page can overlap multiple 8 m render tiles.
        // Include every tile whose core plus mesher halo can read this page.
        int minTileX = Math.Max(0, pageMinX - halo) / tileCells;
        int minTileY = Math.Max(0, pageMinY - halo) / tileCells;
        int minTileZ = Math.Max(0, pageMinZ - halo) / tileCells;
        int maxTileX = Math.Min(tileCountX - 1, (pageMaxX + halo) / tileCells);
        int maxTileY = Math.Min(tileCountY - 1, (pageMaxY + halo) / tileCells);
        int maxTileZ = Math.Min(tileCountZ - 1, (pageMaxZ + halo) / tileCells);

        for (int z = minTileZ; z <= maxTileZ; z++)
        for (int x = minTileX; x <= maxTileX; x++)
        {
            TerrainChunkColumnCoord column = new(x, z);
            _editedVerticalTileMasks.TryGetValue(column, out ulong mask);
            for (int y = minTileY; y <= maxTileY && y < 64; y++)
                mask |= 1UL << y;

            _editedVerticalTileMasks[column] = mask;
        }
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
