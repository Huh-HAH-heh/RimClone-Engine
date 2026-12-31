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
    public const int InitialPageReserveCount = 1024;
    public const float VoxelSizeMeters = TerrainGrid.SampleSpacingMeters * SampleStride;
    public const float PageSizeMeters = BrickSize * VoxelSizeMeters;
    public const float DistanceBandMeters = 8f;
    public const int DistanceBandQ8 = 8 * 256;
    public const int PagePatchHaloSamples = SampleStride * 2;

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

    public TerrainVolumeBenchTile[] Tiles { get; private set; }
    public uint[] PageTable { get; }
    public int AllocatedPageCount => Tiles.Length;
    public short[] SignedDistanceQ8 { get; private set; }
    public uint[] MaterialFlags { get; private set; }
    public long SourceVersion { get; private set; }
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
        int[] pageZeroMaterialSamples = ArrayPool<int>.Shared.Rent(scratchLength);
        int[] pageProjectedMaterialSamples = ArrayPool<int>.Shared.Rent(scratchLength);
        int[] pageQ8SaturatedSamples = ArrayPool<int>.Shared.Rent(scratchLength);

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
                int zeroMaterialSamples = 0;
                int projectedMaterialSamples = 0;
                int q8SaturatedSamples = 0;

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
                        globalX, globalY, globalZ, knownSolid, out bool materialProjected);
                    if (knownSolid && material == 0)
                        zeroMaterialSolidSamples++;
                    if (inSourceBounds)
                    {
                        if (material == 0)
                            zeroMaterialSamples++;
                        if (materialProjected)
                            projectedMaterialSamples++;
                        if (Math.Abs((int)signedDistance) == DistanceBandQ8)
                            q8SaturatedSamples++;
                    }
                    if (!knownSolid && inSourceBounds && material != 0)
                        airMaterialSamples++;

                    if (inSourceBounds && material == 0)
                        material = 1;
                    ushort flags = source.GetFlags(globalX, globalY, globalZ);
                    attributes[index] = material | ((uint)flags << 16);
                }

                pageMinimum[page] = minimum;
                pageMaximum[page] = maximum;
                pageSolidSamples[page] = solidSamples;
                pageZeroMaterialSolidSamples[page] = zeroMaterialSolidSamples;
                pageAirSamples[page] = airSamples;
                pageAirMaterialSamples[page] = airMaterialSamples;
                pageZeroMaterialSamples[page] = zeroMaterialSamples;
                pageProjectedMaterialSamples[page] = projectedMaterialSamples;
                pageQ8SaturatedSamples[page] = q8SaturatedSamples;
            });

            int mixedSignPages = 0;
            int invalidPageTableEntries = 0;
            int solidSentinelEntries = 0;
            int airSentinelEntries = 0;
            long solidSamplesTotal = 0;
            long zeroMaterialSolidSamplesTotal = 0;
            long airSamplesTotal = 0;
            long airMaterialSamplesTotal = 0;
            long zeroMaterialSamplesTotal = 0;
            long projectedMaterialSamplesTotal = 0;
            long q8SaturatedSamplesTotal = 0;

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
                zeroMaterialSamplesTotal += pageZeroMaterialSamples[page];
                projectedMaterialSamplesTotal += pageProjectedMaterialSamples[page];
                q8SaturatedSamplesTotal += pageQ8SaturatedSamples[page];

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
                $"airMaterialFillPct={(airSamplesTotal == 0 ? 0d : airMaterialSamplesTotal * 100d / airSamplesTotal):0.##} " +
                $"materialZeroInBounds={zeroMaterialSamplesTotal} materialProjected={projectedMaterialSamplesTotal} " +
                $"q8Saturated={q8SaturatedSamplesTotal}");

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
            ArrayPool<int>.Shared.Return(pageZeroMaterialSamples, clearArray: false);
            ArrayPool<int>.Shared.Return(pageProjectedMaterialSamples, clearArray: false);
            ArrayPool<int>.Shared.Return(pageQ8SaturatedSamples, clearArray: false);
        }
    }

    public bool ContainsWorldPosition(Vector3 position) =>
        position.X >= BoundsMin.X && position.X <= BoundsMax.X &&
        position.Y >= BoundsMin.Y && position.Y <= BoundsMax.Y &&
        position.Z >= BoundsMin.Z && position.Z <= BoundsMax.Z;

    // Called on the frame thread after the patch was built and its GPU upload
    // was queued. Workers never mutate this metadata.
    public void ApplyPageAllocations(in TerrainVolumePagePatchBatch batch)
    {
        if (batch.SourceVersion < SourceVersion)
            throw new InvalidOperationException(
                $"Sparse page patch version regressed: active={SourceVersion}, patch={batch.SourceVersion}.");

        if (batch.NewPages.Length == 0)
        {
            if (batch.TotalAllocatedPageCount != Tiles.Length)
                throw new InvalidOperationException("Sparse page allocation count changed without allocation records.");
            SourceVersion = batch.SourceVersion;
            return;
        }

        if (batch.TotalAllocatedPageCount != checked(Tiles.Length + batch.NewPages.Length))
            throw new InvalidOperationException("Sparse page allocation result is not contiguous.");

        // Validate the complete allocation set before mutating the live CPU page table.
        // If one mapping is stale, the snapshot remains fully unchanged.
        for (int i = 0; i < batch.NewPages.Length; i++)
        {
            TerrainVolumePageAllocation allocation = batch.NewPages[i];
            int expectedPage = Tiles.Length + i;
            if (allocation.PageIndex != expectedPage)
                throw new InvalidOperationException(
                    $"Sparse page allocation is not sequential: expected {expectedPage}, got {allocation.PageIndex}.");
            if ((uint)allocation.PageTableIndex >= (uint)PageTable.Length)
                throw new ArgumentOutOfRangeException(nameof(batch), "New SparseBrick page-table index is outside the table.");

            uint previous = PageTable[allocation.PageTableIndex];
            if (previous != AirPageIndex && previous != SolidPageIndex)
                throw new InvalidOperationException(
                    $"SparseBrick page-table entry {allocation.PageTableIndex} was already allocated.");
        }

        var expandedTiles = new TerrainVolumeBenchTile[batch.TotalAllocatedPageCount];
        Tiles.CopyTo(expandedTiles, 0);
        for (int i = 0; i < batch.NewPages.Length; i++)
        {
            TerrainVolumePageAllocation allocation = batch.NewPages[i];
            expandedTiles[allocation.PageIndex] = allocation.Tile;
            PageTable[allocation.PageTableIndex] = checked((uint)allocation.PageIndex);
        }

        Tiles = expandedTiles;
        SourceVersion = batch.SourceVersion;
    }

    /// <summary>
    /// Rebuilds only 8^3 pages touched by an edit. The immutable source snapshot
    /// is captured after the edit commit, so sampling never reads live blocks.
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
            return TerrainVolumePagePatchBatch.Empty(source.Version, active.AllocatedPageCount);
        }

        byte[] dirtyPageMask = ArrayPool<byte>.Shared.Rent(Math.Max(1, active.Tiles.Length));
        byte[] newPageMask = ArrayPool<byte>.Shared.Rent(Math.Max(1, PageTableLength));
        Array.Clear(dirtyPageMask, 0, active.Tiles.Length);
        Array.Clear(newPageMask, 0, PageTableLength);

        try
        {
            int dirtyPageCount = 0;
            int newPageCount = 0;

            // The worker only reads snapshot metadata. New page-table mappings are
            // returned in the batch and applied later by the render thread.
            foreach (TerrainSampleBounds bounds in changedBounds)
            {
                if (bounds.IsEmpty)
                    continue;

                int minX = Math.Clamp(bounds.MinX - PagePatchHaloSamples, 0, source.WidthSamples - 1);
                int minY = Math.Clamp(bounds.MinY - PagePatchHaloSamples, 0, source.HeightSamples - 1);
                int minZ = Math.Clamp(bounds.MinZ - PagePatchHaloSamples, 0, source.DepthSamples - 1);
                int maxX = Math.Clamp(bounds.MaxX + PagePatchHaloSamples, 0, source.WidthSamples - 1);
                int maxY = Math.Clamp(bounds.MaxY + PagePatchHaloSamples, 0, source.HeightSamples - 1);
                int maxZ = Math.Clamp(bounds.MaxZ + PagePatchHaloSamples, 0, source.DepthSamples - 1);

                int minPageX = Math.Max(0, minX / SampleStride / BrickSize - active.StartTileXForSnapshot);
                int minPageY = Math.Max(0, minY / SampleStride / BrickSize);
                int minPageZ = Math.Max(0, minZ / SampleStride / BrickSize - active.StartTileZForSnapshot);
                int maxPageX = Math.Min(PageCountX - 1, maxX / SampleStride / BrickSize - active.StartTileXForSnapshot);
                int maxPageY = Math.Min(PageCountY - 1, maxY / SampleStride / BrickSize);
                int maxPageZ = Math.Min(PageCountZ - 1, maxZ / SampleStride / BrickSize - active.StartTileZForSnapshot);

                if (minPageX > maxPageX || minPageY > maxPageY || minPageZ > maxPageZ)
                    continue;

                for (int z = minPageZ; z <= maxPageZ; z++)
                for (int y = minPageY; y <= maxPageY; y++)
                for (int x = minPageX; x <= maxPageX; x++)
                {
                    int tableIndex = PageTableIndex(x, y, z);
                    uint page = active.PageTable[tableIndex];
                    if (page < active.Tiles.Length)
                    {
                        int pageIndex = checked((int)page);
                        if (dirtyPageMask[pageIndex] == 0)
                        {
                            dirtyPageMask[pageIndex] = 1;
                            dirtyPageCount++;
                        }
                    }
                    else if (page == AirPageIndex || page == SolidPageIndex)
                    {
                        if (newPageMask[tableIndex] == 0)
                        {
                            newPageMask[tableIndex] = 1;
                            newPageCount++;
                        }
                    }
                    else
                    {
                        throw new InvalidOperationException(
                            $"SparseBrick page-table entry {tableIndex} contains invalid page index {page}.");
                    }
                }
            }

            int patchPageCount = checked(dirtyPageCount + newPageCount);
            if (patchPageCount == 0)
            {
                TerrainDiagnostics.Bench(
                    $"SPARSE_EDIT_PAGE_PATCH_EMPTY version={source.Version} " +
                    $"reason=no-touched-pages pageSizeM={PageSizeMeters:0.###}");
                return TerrainVolumePagePatchBatch.Empty(source.Version, active.AllocatedPageCount);
            }

            int totalAllocatedPageCount = checked(active.AllocatedPageCount + newPageCount);
            var pageIndices = new int[patchPageCount];
            var pageTiles = new TerrainVolumeBenchTile[patchPageCount];
            var newPages = new TerrainVolumePageAllocation[newPageCount];

            int pageWrite = 0;
            for (int page = 0; page < active.Tiles.Length; page++)
            {
                if (dirtyPageMask[page] == 0)
                    continue;
                pageIndices[pageWrite] = page;
                pageTiles[pageWrite] = active.Tiles[page];
                pageWrite++;
            }

            int newPageWrite = 0;
            for (int tableIndex = 0; tableIndex < PageTableLength; tableIndex++)
            {
                if (newPageMask[tableIndex] == 0)
                    continue;

                DecodePage(tableIndex, out int x, out int y, out int z);
                int pageIndex = checked(active.AllocatedPageCount + newPageWrite);
                var tile = new TerrainVolumeBenchTile(x, y, z);
                newPages[newPageWrite] = new TerrainVolumePageAllocation(tableIndex, pageIndex, tile);
                pageIndices[pageWrite] = pageIndex;
                pageTiles[pageWrite] = tile;
                newPageWrite++;
                pageWrite++;
            }

            if (pageWrite != patchPageCount || newPageWrite != newPageCount)
                throw new InvalidOperationException("Sparse page patch allocation count mismatch.");

            int sampleCount = checked(patchPageCount * ValuesPerBrick);
            var distances = new short[sampleCount];
            var attributes = new uint[sampleCount];
            int materialZeroSamples = 0;
            int materialProjectedSamples = 0;
            int q8SaturatedSamples = 0;

            for (int patch = 0; patch < patchPageCount; patch++)
            {
                TerrainVolumeBenchTile tile = pageTiles[patch];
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
                    short signedDistance = EncodeSignedDistanceFromMainDensity(density);
                    distances[destination + localIndex] = signedDistance;
                    bool inSourceBounds =
                        (uint)globalX < (uint)source.WidthSamples &&
                        (uint)globalY < (uint)source.HeightSamples &&
                        (uint)globalZ < (uint)source.DepthSamples;
                    ushort material = source.GetMaterialId(
                        globalX, globalY, globalZ, knownSolid: density > 0f,
                        out bool materialProjected);
                    if (inSourceBounds)
                    {
                        if (material == 0)
                            materialZeroSamples++;
                        if (materialProjected)
                            materialProjectedSamples++;
                        if (Math.Abs((int)signedDistance) == DistanceBandQ8)
                            q8SaturatedSamples++;
                        if (material == 0)
                            material = 1;
                    }
                    ushort flags = source.GetFlags(globalX, globalY, globalZ);
                    attributes[destination + localIndex] =
                        material | ((uint)flags << 16);
                }
            }

            TerrainDiagnostics.Bench(
                $"SPARSE_EDIT_PAGE_PATCH_BUILT version={source.Version} pages={patchPageCount} " +
                $"newPages={newPageCount} totalAllocated={totalAllocatedPageCount} " +
                $"pageSizeM={PageSizeMeters:0.###} patchHaloM={PagePatchHaloSamples * TerrainGrid.SampleSpacingMeters:0.###} " +
                $"samples={sampleCount} sdfQ8Bytes={distances.Length * sizeof(short):N0} " +
                $"materialFlagsBytes={attributes.Length * sizeof(uint):N0} " +
                $"materialZeroInBounds={materialZeroSamples} materialProjected={materialProjectedSamples} " +
                $"q8Saturated={q8SaturatedSamples} bounds={changedBounds.Length}");
            return new TerrainVolumePagePatchBatch(
                source.Version, pageIndices, pageTiles, newPages,
                distances, attributes, totalAllocatedPageCount);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(dirtyPageMask, clearArray: false);
            ArrayPool<byte>.Shared.Return(newPageMask, clearArray: false);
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

internal readonly record struct TerrainVolumePageAllocation(
    int PageTableIndex,
    int PageIndex,
    TerrainVolumeBenchTile Tile);

internal readonly record struct TerrainVolumePagePatchBatch(
    long SourceVersion,
    int[] PageIndices,
    TerrainVolumeBenchTile[] PageTiles,
    TerrainVolumePageAllocation[] NewPages,
    short[] SignedDistanceQ8,
    uint[] MaterialFlags,
    int TotalAllocatedPageCount)
{
    public static TerrainVolumePagePatchBatch Empty(long sourceVersion, int totalAllocatedPageCount) =>
        new(sourceVersion, [], [], [], [], [], totalAllocatedPageCount);

    public int PageCount => PageIndices.Length;
    public int NewPageCount => NewPages.Length;
}

internal enum TerrainVolumeBenchMode
{
    SparseBrick,
}
