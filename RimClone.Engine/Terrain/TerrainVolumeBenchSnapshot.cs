using System.Buffers;
using System.Numerics;
using RimClone.Engine.Diagnostics;

namespace RimClone.Engine.Terrain;

/// <summary>
/// Immutable full-world SparseBrick snapshot. The authoritative source remains 1 m;
/// this global overview samples it at a coarser pitch.
/// </summary>
internal sealed class TerrainVolumeBenchSnapshot
{
    public const int BrickSize = 8;
    public const int SampleStride = 4;
    public const float VoxelSizeMeters = TerrainGrid.SampleSpacingMeters * SampleStride;
    public const float PageSizeMeters = BrickSize * VoxelSizeMeters;
    public const float DistanceBandMeters = 8f;

    public const int RegionWidthMeters = TerrainWorldData.WorldSizeMeters;
    public const int RegionDepthMeters = TerrainWorldData.WorldSizeMeters;
    public const float RegionHalfWidthMeters = RegionWidthMeters * 0.5f;
    public const float RegionHalfDepthMeters = RegionDepthMeters * 0.5f;
    public const int SampleCountX = RegionWidthMeters / SampleStride + 1;
    public const int SampleCountY = (int)(TerrainWorldData.WorldHeightMeters / VoxelSizeMeters) + 1;
    public const int SampleCountZ = SampleCountX;
    public const int PageCountX = (SampleCountX + BrickSize - 1) / BrickSize;
    public const int PageCountY = (SampleCountY + BrickSize - 1) / BrickSize;
    public const int PageCountZ = (SampleCountZ + BrickSize - 1) / BrickSize;
    public const int StartTileX = 0;
    public const int StartTileZ = 0;

    public const uint SolidPageIndex = uint.MaxValue - 1u;
    public const uint AirPageIndex = uint.MaxValue;
    public const int ValuesPerBrick = BrickSize * BrickSize * BrickSize;
    public const int AttributesPerBrick = ValuesPerBrick;
    public const int FineTilesPerPage = BrickSize * SampleStride / TerrainGrid.RenderTileCells;
    public const int FineTilesPerPageY = FineTilesPerPage;
    public const int PageTableLength = PageCountX * PageCountY * PageCountZ;

    public TerrainVolumeBenchTile[] Tiles { get; }
    public uint[] PageTable { get; }
    public short[] SignedDistanceQ8 { get; private set; }
    public uint[] MaterialFlags { get; private set; }
    public long SourceVersion { get; }
    public Vector3 BoundsMin { get; }
    public Vector3 BoundsMax { get; }
    public int StartTileXForSnapshot { get; }
    public int StartTileZForSnapshot { get; }
    public long CpuPayloadBytes =>
        CpuMetadataBytes + CpuBuildPayloadBytes;

    public long CpuMetadataBytes =>
        (long)PageTable.Length * sizeof(uint) +
        (long)Tiles.Length * sizeof(int) * 3;

    public long CpuBuildPayloadBytes =>
        (long)SignedDistanceQ8.Length * sizeof(short) +
        (long)MaterialFlags.Length * sizeof(uint);

    /// <summary>
    /// Releases the large managed source arrays after their contents have been
    /// uploaded to persistent GPU buffers. Page metadata stays available for
    /// incremental edits and page-table lookups.
    /// </summary>
    public long ReleaseCpuBuildPayload()
    {
        long releasedBytes = CpuBuildPayloadBytes;
        SignedDistanceQ8 = Array.Empty<short>();
        MaterialFlags = Array.Empty<uint>();
        return releasedBytes;
    }

    private TerrainVolumeBenchSnapshot(
        TerrainVolumeBenchTile[] tiles,
        uint[] pageTable,
        short[] signedDistanceQ8,
        uint[] materialFlags,
        long sourceVersion,
        int startTileX = StartTileX,
        int startTileZ = StartTileZ)
    {
        StartTileXForSnapshot = startTileX;
        StartTileZForSnapshot = startTileZ;
        Tiles = tiles;
        PageTable = pageTable;
        SignedDistanceQ8 = signedDistanceQ8;
        MaterialFlags = materialFlags;
        SourceVersion = sourceVersion;
        BoundsMin = new Vector3(-RegionHalfWidthMeters, 0f, -RegionHalfDepthMeters);
        BoundsMax = new Vector3(RegionHalfWidthMeters, TerrainWorldData.WorldHeightMeters, RegionHalfDepthMeters);
    }

    public static TerrainVolumePageSelection SelectPages(TerrainWorldData world)
    {
        ArgumentNullException.ThrowIfNull(world);

        int fineTileCountX = (world.WidthCells + TerrainGrid.RenderTileCells - 1) /
                             TerrainGrid.RenderTileCells;
        int fineTileCountZ = (world.DepthCells + TerrainGrid.RenderTileCells - 1) /
                             TerrainGrid.RenderTileCells;
        int fineTileCountY = (world.HeightCells + TerrainGrid.RenderTileCells - 1) /
                             TerrainGrid.RenderTileCells;

        int pageTableLength = PageTableLength;
        byte[] selectedPageMask = ArrayPool<byte>.Shared.Rent(pageTableLength);
        Array.Clear(selectedPageMask, 0, pageTableLength);

        try
        {
            int selectedCount = 0;
            var solidTopPageY = new byte[PageCountX * PageCountZ];
            Array.Fill(solidTopPageY, byte.MaxValue);

            for (int localZ = 0; localZ < PageCountZ; localZ++)
            {
                int fineBaseZ = localZ * FineTilesPerPage;
                for (int localX = 0; localX < PageCountX; localX++)
                {
                    int fineBaseX = localX * FineTilesPerPage;
                    ulong coarseMask = 0UL;

                    // Every 32 m render page aggregates the existing selector over 4x4 of its 8 m columns.
                    for (int fineZ = 0; fineZ < FineTilesPerPage; fineZ++)
                    for (int fineX = 0; fineX < FineTilesPerPage; fineX++)
                    {
                        int tileX = Math.Min(fineBaseX + fineX, fineTileCountX - 1);
                        int tileZ = Math.Min(fineBaseZ + fineZ, fineTileCountZ - 1);
                        TerrainVerticalTileSelection childSelection =
                            world.GetProceduralVerticalTileSelection(tileX, tileZ, fineTileCountY);

                        ulong fineMask = childSelection.TileMask |
                                         world.GetEditedVerticalTileMask(tileX, tileZ);
                        while (fineMask != 0UL)
                        {
                            int fineY = BitOperations.TrailingZeroCount(fineMask);
                            fineMask &= fineMask - 1UL;
                            coarseMask |= 1UL << (fineY / FineTilesPerPageY);
                        }
                    }

                    if (coarseMask == 0UL)
                        continue;

                    // Child columns may have different elevations. Keep the full
                    // interval between their lowest and highest candidate pages.
                    int firstPageY = BitOperations.TrailingZeroCount(coarseMask);
                    int lastPageY = BitOperations.Log2(coarseMask);
                    solidTopPageY[localZ * PageCountX + localX] = (byte)lastPageY;

                    for (int pageY = firstPageY; pageY <= lastPageY; pageY++)
                    {
                        int pageIndex = EncodePage(localX, pageY, localZ);
                        if (selectedPageMask[pageIndex] == 0)
                        {
                            selectedPageMask[pageIndex] = 1;
                            selectedCount++;
                        }
                    }
                }
            }

            var pages = new TerrainVolumeBenchTile[selectedCount];
            int pageWrite = 0;
            for (int pageIndex = 0; pageIndex < pageTableLength; pageIndex++)
            {
                if (selectedPageMask[pageIndex] == 0)
                    continue;

                DecodePage(pageIndex, out int x, out int y, out int z);
                pages[pageWrite++] = new TerrainVolumeBenchTile(x, y, z);
            }

            return new TerrainVolumePageSelection(pages, solidTopPageY);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(selectedPageMask, clearArray: false);
        }
    }

    public static TerrainVolumeBenchSnapshot Build(
        TerrainDensitySnapshot source,
        TerrainVolumeBenchTile[] selectedPages,
        int maxDegreeOfParallelism = 0) =>
        Build(source, new TerrainVolumePageSelection(selectedPages, []), maxDegreeOfParallelism);

    public static TerrainVolumeBenchSnapshot Build(
        TerrainDensitySnapshot source,
        TerrainVolumePageSelection selection,
        int maxDegreeOfParallelism = 0)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(selection);
        TerrainVolumeBenchTile[] selectedPages = selection.Tiles;

        int pageTableLength = PageTableLength;
        var pageTable = new uint[pageTableLength];
        Array.Fill(pageTable, AirPageIndex);

        if (selection.SolidTopPageY.Length != 0)
        {
            if (selection.SolidTopPageY.Length != PageCountX * PageCountZ)
                throw new ArgumentException("Solid fallback table has an invalid column count.", nameof(selection));

            for (int z = 0; z < PageCountZ; z++)
            for (int x = 0; x < PageCountX; x++)
            {
                int topSolidY = selection.SolidTopPageY[z * PageCountX + x];
                if (topSolidY >= PageCountY)
                    continue;

                for (int y = 0; y <= topSolidY; y++)
                    pageTable[PageTableIndex(x, y, z)] = SolidPageIndex;
            }
        }

        int sampleCount = checked(selectedPages.Length * ValuesPerBrick);
        var values = new short[sampleCount];
        var attributes = new uint[sampleCount];

        for (int page = 0; page < selectedPages.Length; page++)
        {
            TerrainVolumeBenchTile tile = selectedPages[page];
            int tableIndex = PageTableIndex(tile.X, tile.Y, tile.Z);
            pageTable[tableIndex] = checked((uint)page);
        }

        // Per-page diagnostic scratch is pooled; the page payload arrays below are
        // snapshot-owned and remain resident until the GPU upload completes.
        int scratchLength = Math.Max(1, selectedPages.Length);
        short[] pageMinimum = ArrayPool<short>.Shared.Rent(scratchLength);
        short[] pageMaximum = ArrayPool<short>.Shared.Rent(scratchLength);
        int[] pageSolidSamples = ArrayPool<int>.Shared.Rent(scratchLength);
        int[] pageZeroMaterialSolidSamples = ArrayPool<int>.Shared.Rent(scratchLength);
        int[] pageAirSamples = ArrayPool<int>.Shared.Rent(scratchLength);
        int[] pageAirMaterialSamples = ArrayPool<int>.Shared.Rent(scratchLength);

        try
        {
            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = maxDegreeOfParallelism > 0
                    ? maxDegreeOfParallelism
                    : Math.Max(1, Environment.ProcessorCount - 1)
            };

            Parallel.For(0, selectedPages.Length, options, page =>
            {
                TerrainVolumeBenchTile tile = selectedPages[page];
                int startX = (StartTileX + tile.X) * BrickSize * SampleStride;
                int startY = tile.Y * BrickSize * SampleStride;
                int startZ = (StartTileZ + tile.Z) * BrickSize * SampleStride;
                int destination = page * ValuesPerBrick;
                short minimum = short.MaxValue;
                short maximum = short.MinValue;
                int solidSamples = 0;
                int zeroMaterialSolidSamples = 0;
                int airSamples = 0;
                int airMaterialSamples = 0;

                for (int z = 0; z < BrickSize; z++)
                for (int y = 0; y < BrickSize; y++)
                for (int x = 0; x < BrickSize; x++)
                {
                    int globalX = startX + x * SampleStride;
                    int globalY = startY + y * SampleStride;
                    int globalZ = startZ + z * SampleStride;
                    float sourceDensity = source.GetDensity(globalX, globalY, globalZ);
                    int localIndex = x + y * BrickSize + z * BrickSize * BrickSize;
                    int index = destination + localIndex;

                    // SparseBrick stores negative values inside; source density is positive inside.
                    short signedDistance = EncodeSignedDistanceFromMainDensity(sourceDensity);
                    values[index] = signedDistance;
                    minimum = Math.Min(minimum, signedDistance);
                    maximum = Math.Max(maximum, signedDistance);

                    bool knownSolid = sourceDensity > 0f;
                    bool inSourceBounds =
                        (uint)globalX < (uint)source.WidthSamples &&
                        (uint)globalY < (uint)source.HeightSamples &&
                        (uint)globalZ < (uint)source.DepthSamples;
                    if (knownSolid)
                        solidSamples++;
                    else if (inSourceBounds)
                        airSamples++;

                    ushort material = source.GetMaterialId(
                        globalX, globalY, globalZ, knownSolid);
                    if (knownSolid && material == 0)
                        zeroMaterialSolidSamples++;
                    if (!knownSolid && inSourceBounds && material != 0)
                        airMaterialSamples++;

                    ushort flags = source.GetFlags(globalX, globalY, globalZ);
                    attributes[index] = material | ((uint)flags << 16);
                }

                pageMinimum[page] = minimum;
                pageMaximum[page] = maximum;
                pageSolidSamples[page] = solidSamples;
                pageZeroMaterialSolidSamples[page] = zeroMaterialSolidSamples;
                pageAirSamples[page] = airSamples;
                pageAirMaterialSamples[page] = airMaterialSamples;
            });

            int mixedSignPages = 0;
            int invalidPageTableEntries = 0;
            int solidSentinelEntries = 0;
            int airSentinelEntries = 0;
            long solidSamplesTotal = 0;
            long zeroMaterialSolidSamplesTotal = 0;
            long airSamplesTotal = 0;
            long airMaterialSamplesTotal = 0;

            for (int page = 0; page < selectedPages.Length; page++)
            {
                TerrainVolumeBenchTile tile = selectedPages[page];
                int tableIndex = PageTableIndex(tile.X, tile.Y, tile.Z);
                if (pageTable[tableIndex] != (uint)page)
                    invalidPageTableEntries++;

                solidSamplesTotal += pageSolidSamples[page];
                zeroMaterialSolidSamplesTotal += pageZeroMaterialSolidSamples[page];
                airSamplesTotal += pageAirSamples[page];
                airMaterialSamplesTotal += pageAirMaterialSamples[page];

                if (pageMinimum[page] < 0 && pageMaximum[page] > 0)
                    mixedSignPages++;
            }

            for (int i = 0; i < pageTable.Length; i++)
            {
                if (pageTable[i] == SolidPageIndex)
                    solidSentinelEntries++;
                else if (pageTable[i] == AirPageIndex)
                    airSentinelEntries++;
            }

            TerrainDiagnostics.Bench(
                $"VOLUME_SNAPSHOT_INTEGRITY sourceVersion={source.Version} " +
                $"pages={selectedPages.Length} pageTableEntries={pageTable.Length} " +
                $"invalidMappings={invalidPageTableEntries} mixedSignPages={mixedSignPages} " +
                $"solidSentinels={solidSentinelEntries} airSentinels={airSentinelEntries} " +
                $"solidSamples={solidSamplesTotal} solidMaterialZero={zeroMaterialSolidSamplesTotal} " +
                $"solidMaterialZeroPct={(solidSamplesTotal == 0 ? 0d : zeroMaterialSolidSamplesTotal * 100d / solidSamplesTotal):0.##} " +
                $"airSamples={airSamplesTotal} airMaterialSamples={airMaterialSamplesTotal} " +
                $"airMaterialFillPct={(airSamplesTotal == 0 ? 0d : airMaterialSamplesTotal * 100d / airSamplesTotal):0.##}");

            return new TerrainVolumeBenchSnapshot(
                (TerrainVolumeBenchTile[])selectedPages.Clone(),
                pageTable,
                values,
                attributes,
                source.Version);
        }
        finally
        {
            ArrayPool<short>.Shared.Return(pageMinimum, clearArray: false);
            ArrayPool<short>.Shared.Return(pageMaximum, clearArray: false);
            ArrayPool<int>.Shared.Return(pageSolidSamples, clearArray: false);
            ArrayPool<int>.Shared.Return(pageZeroMaterialSolidSamples, clearArray: false);
            ArrayPool<int>.Shared.Return(pageAirSamples, clearArray: false);
            ArrayPool<int>.Shared.Return(pageAirMaterialSamples, clearArray: false);
        }
    }

    public bool ContainsWorldPosition(Vector3 position) =>
        position.X >= BoundsMin.X && position.X <= BoundsMax.X &&
        position.Y >= BoundsMin.Y && position.Y <= BoundsMax.Y &&
        position.Z >= BoundsMin.Z && position.Z <= BoundsMax.Z;

    /// <summary>
    /// Rebuilds only 8^3 pages touched by an edit. The immutable source snapshot
    /// is captured after the edit commit, so worker sampling never reads live blocks.
    /// </summary>
    public static TerrainVolumePagePatchBatch BuildPagePatches(
        TerrainDensitySnapshot source,
        TerrainVolumeBenchSnapshot active,
        TerrainSampleBounds[] changedBounds)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(active);
        ArgumentNullException.ThrowIfNull(changedBounds);
        if (changedBounds.Length == 0)
        {
            TerrainDiagnostics.Bench(
                $"SPARSE_EDIT_PAGE_PATCH_EMPTY version={source.Version} reason=no-changed-bounds");
            return TerrainVolumePagePatchBatch.Empty(source.Version);
        }

        byte[] dirtyPageMask = ArrayPool<byte>.Shared.Rent(Math.Max(1, active.Tiles.Length));
        byte[] missingPageMask = ArrayPool<byte>.Shared.Rent(Math.Max(1, PageTableLength));
        Array.Clear(dirtyPageMask, 0, active.Tiles.Length);
        Array.Clear(missingPageMask, 0, PageTableLength);

        try
        {
            int dirtyPageCount = 0;
            int missingPageCount = 0;

            // Separate brush bounds avoid merging distant strokes into a large
            // rectangle. A bitmap deduplicates pages without per-edit HashSet nodes.
            foreach (TerrainSampleBounds bounds in changedBounds)
            {
                if (bounds.IsEmpty)
                    continue;

                int minX = Math.Clamp(bounds.MinX - SampleStride, 0, source.WidthSamples - 1);
                int minY = Math.Clamp(bounds.MinY - SampleStride, 0, source.HeightSamples - 1);
                int minZ = Math.Clamp(bounds.MinZ - SampleStride, 0, source.DepthSamples - 1);
                int maxX = Math.Clamp(bounds.MaxX + SampleStride, 0, source.WidthSamples - 1);
                int maxY = Math.Clamp(bounds.MaxY + SampleStride, 0, source.HeightSamples - 1);
                int maxZ = Math.Clamp(bounds.MaxZ + SampleStride, 0, source.DepthSamples - 1);

                int minPageX = Math.Max(0, minX / SampleStride / BrickSize - active.StartTileXForSnapshot);
                int minPageY = Math.Max(0, minY / SampleStride / BrickSize);
                int minPageZ = Math.Max(0, minZ / SampleStride / BrickSize - active.StartTileZForSnapshot);
                int maxPageX = Math.Min(PageCountX - 1, maxX / SampleStride / BrickSize - active.StartTileXForSnapshot);
                int maxPageY = Math.Min(PageCountY - 1, maxY / SampleStride / BrickSize);
                int maxPageZ = Math.Min(PageCountZ - 1, maxZ / SampleStride / BrickSize - active.StartTileZForSnapshot);

                if (minPageX > maxPageX ||
                    minPageY > maxPageY ||
                    minPageZ > maxPageZ)
                    continue;

                for (int z = minPageZ; z <= maxPageZ; z++)
                for (int y = minPageY; y <= maxPageY; y++)
                for (int x = minPageX; x <= maxPageX; x++)
                {
                    uint page = active.PageTable[PageTableIndex(x, y, z)];
                    if (page < active.Tiles.Length)
                    {
                        int pageIndex = checked((int)page);
                        if (dirtyPageMask[pageIndex] == 0)
                        {
                            dirtyPageMask[pageIndex] = 1;
                            dirtyPageCount++;
                        }
                    }
                    else
                    {
                        int missingIndex = EncodePage(x, y, z);
                        if (missingPageMask[missingIndex] == 0)
                        {
                            missingPageMask[missingIndex] = 1;
                            missingPageCount++;
                        }
                    }
                }
            }

            if (missingPageCount > 0)
            {
                TerrainDiagnostics.Bench(
                    $"SPARSE_EDIT_PAGE_PATCH_REJECTED reason=unallocated-pages version={source.Version} " +
                    $"residentPages={dirtyPageCount} missingPages={missingPageCount} " +
                    $"pageSizeM={PageSizeMeters:0.###} bounds={changedBounds.Length}");
                throw new InvalidOperationException(
                    $"SparseBrick edit touches {missingPageCount} unallocated 32 m pages. " +
                    "The GPU page table and SSBO capacity must be expanded before this edit can be displayed.");
            }

            if (dirtyPageCount == 0)
            {
                TerrainDiagnostics.Bench(
                    $"SPARSE_EDIT_PAGE_PATCH_EMPTY version={source.Version} " +
                    $"reason=no-resident-pages missingPages=0 pageSizeM={PageSizeMeters:0.###}");
                return TerrainVolumePagePatchBatch.Empty(source.Version);
            }

            var pages = new int[dirtyPageCount];
            int pageWrite = 0;
            for (int page = 0; page < active.Tiles.Length; page++)
                if (dirtyPageMask[page] != 0)
                    pages[pageWrite++] = page;

            int sampleCount = checked(pages.Length * ValuesPerBrick);
            var distances = new short[sampleCount];
            var attributes = new uint[sampleCount];

            for (int patch = 0; patch < pages.Length; patch++)
            {
                int pageIndex = pages[patch];
                TerrainVolumeBenchTile tile = active.Tiles[pageIndex];
                int startX = (active.StartTileXForSnapshot + tile.X) * BrickSize * SampleStride;
                int startY = tile.Y * BrickSize * SampleStride;
                int startZ = (active.StartTileZForSnapshot + tile.Z) * BrickSize * SampleStride;
                int destination = patch * ValuesPerBrick;

                for (int z = 0; z < BrickSize; z++)
                for (int y = 0; y < BrickSize; y++)
                for (int x = 0; x < BrickSize; x++)
                {
                    int globalX = startX + x * SampleStride;
                    int globalY = startY + y * SampleStride;
                    int globalZ = startZ + z * SampleStride;
                    float density = source.GetDensity(globalX, globalY, globalZ);
                    int localIndex = x + y * BrickSize + z * BrickSize * BrickSize;
                    distances[destination + localIndex] =
                        EncodeSignedDistanceFromMainDensity(density);
                    ushort material = source.GetMaterialId(
                        globalX, globalY, globalZ, knownSolid: density > 0f);
                    ushort flags = source.GetFlags(globalX, globalY, globalZ);
                    attributes[destination + localIndex] =
                        material | ((uint)flags << 16);
                }
            }

            TerrainDiagnostics.Bench(
                $"SPARSE_EDIT_PAGE_PATCH_BUILT version={source.Version} pages={pages.Length} " +
                $"pageSizeM={PageSizeMeters:0.###} samples={sampleCount} " +
                $"sdfQ8Bytes={distances.Length * sizeof(short):N0} " +
                $"materialFlagsBytes={attributes.Length * sizeof(uint):N0} bounds={changedBounds.Length}");
            return new TerrainVolumePagePatchBatch(
                source.Version,
                pages,
                distances,
                attributes);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(dirtyPageMask, clearArray: false);
            ArrayPool<byte>.Shared.Return(missingPageMask, clearArray: false);
        }
    }

    public static short EncodeSignedDistanceFromMainDensity(float mainDensity)
    {
        if (!float.IsFinite(mainDensity))
            throw new ArgumentOutOfRangeException(nameof(mainDensity));

        float signedDistance = Math.Clamp(
            -mainDensity,
            -DistanceBandMeters,
            DistanceBandMeters);
        return TerrainWorldData.QuantizeDensity(signedDistance);
    }

    public static float DecodeSignedDistance(short quantized) =>
        quantized / (float)TerrainGrid.DensityQuantization;

    public static int PageTableIndex(int x, int y, int z)
    {
        if ((uint)x >= PageCountX)
            throw new ArgumentOutOfRangeException(nameof(x));
        if ((uint)y >= PageCountY)
            throw new ArgumentOutOfRangeException(nameof(y));
        if ((uint)z >= PageCountZ)
            throw new ArgumentOutOfRangeException(nameof(z));

        return checked((z * PageCountY + y) * PageCountX + x);
    }

    private static int EncodePage(int x, int y, int z) =>
        (z * PageCountY + y) * PageCountX + x;

    private static void DecodePage(int encoded, out int x, out int y, out int z)
    {
        x = encoded % PageCountX;
        int yz = encoded / PageCountX;
        y = yz % PageCountY;
        z = yz / PageCountY;
    }
}

internal sealed record TerrainVolumePageSelection(
    TerrainVolumeBenchTile[] Tiles,
    byte[] SolidTopPageY);

internal readonly record struct TerrainVolumeBenchTile(int X, int Y, int Z);

internal readonly record struct TerrainVolumePagePatchBatch(
    long SourceVersion,
    int[] PageIndices,
    short[] SignedDistanceQ8,
    uint[] MaterialFlags)
{
    public static TerrainVolumePagePatchBatch Empty(long sourceVersion) =>
        new(sourceVersion, [], [], []);

    public int PageCount => PageIndices.Length;
}

internal enum TerrainVolumeBenchMode
{
    SparseBrick,
}
