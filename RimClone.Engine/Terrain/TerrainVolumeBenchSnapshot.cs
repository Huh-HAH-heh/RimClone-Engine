using System.Numerics;
using System.Runtime.InteropServices;
using RimClone.Engine.Diagnostics;

namespace RimClone.Engine.Terrain;

/// <summary>
/// One immutable benchmark snapshot shared by the Vulkan Sparse Brick and NanoVDB
/// render paths. The source remains the actual TerrainWorldData revision from main.
/// One page matches the engine's existing 8 m render tile and NanoVDB's 8^3 leaf.
/// </summary>
internal sealed class TerrainVolumeBenchSnapshot
{
    public const int BrickSize = 8;
    public const float VoxelSizeMeters = TerrainGrid.SampleSpacingMeters;
    public const float DistanceBandMeters = 8f;

    public const int RegionWidthMeters = 1_536;
    public const int RegionDepthMeters = 1_024;
    public const float RegionHalfWidthMeters = RegionWidthMeters * 0.5f;
    public const float RegionHalfDepthMeters = RegionDepthMeters * 0.5f;
    public const int PageCountX = RegionWidthMeters / BrickSize;
    public const int PageCountY = (int)(TerrainWorldData.WorldHeightMeters / BrickSize) + 1;
    public const int PageCountZ = RegionDepthMeters / BrickSize;
    public const int StartTileX =
        (int)((TerrainWorldData.WorldHalfSizeMeters - RegionHalfWidthMeters) / BrickSize);
    public const int StartTileZ =
        (int)((TerrainWorldData.WorldHalfSizeMeters - RegionHalfDepthMeters) / BrickSize);

    public const int ValuesPerBrick = BrickSize * BrickSize * BrickSize;
    public const int AttributesPerBrick = ValuesPerBrick;
    public const int PageTableLength = PageCountX * PageCountY * PageCountZ;
    public const int InputHeaderBytes = 56;
    public const uint InputMagic = 0x31564C52u; // RCLV1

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

    public static TerrainVolumeBenchTile[] SelectPages(TerrainWorldData world)
    {
        ArgumentNullException.ThrowIfNull(world);

        int tileCountY = PageCountY;
        var selected = new HashSet<int>(PageCountX * PageCountZ * 2);

        for (int localZ = 0; localZ < PageCountZ; localZ++)
        {
            int tileZ = StartTileZ + localZ;
            for (int localX = 0; localX < PageCountX; localX++)
            {
                int tileX = StartTileX + localX;
                TerrainVerticalTileSelection selection =
                    world.GetProceduralVerticalTileSelection(tileX, tileZ, tileCountY);

                ulong mask = IncludeSolidInteriorPages(
                    selection.TileMask | world.GetEditedVerticalTileMask(tileX, tileZ),
                    tileCountY);
                while (mask != 0UL)
                {
                    int tileY = BitOperations.TrailingZeroCount(mask);
                    mask &= mask - 1UL;
                    AddPageHalo(selected, localX, tileY, localZ);
                }
            }
        }

        // A full 3D page halo keeps trilinear SDF reads and finite-difference
        // normals valid when a sample crosses any 8 m page face, edge or corner.
        var basePages = selected.ToArray();
        foreach (int encoded in basePages)
        {
            DecodePage(encoded, out int x, out int y, out int z);
            for (int dy = -1; dy <= 1; dy++)
            for (int dz = -1; dz <= 1; dz++)
            for (int dx = -1; dx <= 1; dx++)
            {
                int nx = x + dx;
                int ny = y + dy;
                int nz = z + dz;
                if ((uint)nx >= PageCountX ||
                    (uint)ny >= PageCountY ||
                    (uint)nz >= PageCountZ)
                    continue;
                selected.Add(EncodePage(nx, ny, nz));
            }
        }

        int[] ordered = selected.ToArray();
        Array.Sort(ordered);
        var result = new TerrainVolumeBenchTile[ordered.Length];
        for (int i = 0; i < ordered.Length; i++)
        {
            DecodePage(ordered[i], out int x, out int y, out int z);
            result[i] = new TerrainVolumeBenchTile(x, y, z);
        }

        return result;
    }

    public static TerrainVolumeBenchSnapshot Build(
        TerrainLodSelectionSnapshot source,
        TerrainVolumeBenchTile[] selectedPages,
        int maxDegreeOfParallelism = 0)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(selectedPages);

        int pageTableLength = PageTableLength;
        var pageTable = new uint[pageTableLength];
        Array.Fill(pageTable, uint.MaxValue);

        int sampleCount = checked(selectedPages.Length * ValuesPerBrick);
        var values = new short[sampleCount];
        var attributes = new uint[sampleCount];

        for (int page = 0; page < selectedPages.Length; page++)
        {
            TerrainVolumeBenchTile tile = selectedPages[page];
            int tableIndex = PageTableIndex(tile.X, tile.Y, tile.Z);
            pageTable[tableIndex] = checked((uint)page);
        }

        // Per-page diagnostics are written by the same worker that fills each page.
        // This avoids global atomics and adds no per-sample allocation.
        var pageMinimum = new short[selectedPages.Length];
        var pageMaximum = new short[selectedPages.Length];
        var pageSolidSamples = new int[selectedPages.Length];
        var pageZeroMaterialSolidSamples = new int[selectedPages.Length];

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = maxDegreeOfParallelism > 0
                ? maxDegreeOfParallelism
                : Math.Max(1, Environment.ProcessorCount - 1)
        };

        Parallel.For(0, selectedPages.Length, options, page =>
        {
            TerrainVolumeBenchTile tile = selectedPages[page];
            int startX = (StartTileX + tile.X) * BrickSize;
            int startY = tile.Y * BrickSize;
            int startZ = (StartTileZ + tile.Z) * BrickSize;
            int destination = page * ValuesPerBrick;
            short minimum = short.MaxValue;
            short maximum = short.MinValue;
            int solidSamples = 0;
            int zeroMaterialSolidSamples = 0;

            for (int z = 0; z < BrickSize; z++)
            for (int y = 0; y < BrickSize; y++)
            for (int x = 0; x < BrickSize; x++)
            {
                int globalX = startX + x;
                int globalY = startY + y;
                int globalZ = startZ + z;
                float sourceDensity = source.GetDensity(globalX, globalY, globalZ);
                int localIndex = x + y * BrickSize + z * BrickSize * BrickSize;
                int index = destination + localIndex;

                // NanoVDB LevelSet uses negative values inside and positive
                // values outside. main's density uses the opposite convention.
                short signedDistance = EncodeSignedDistanceFromMainDensity(sourceDensity);
                values[index] = signedDistance;
                minimum = Math.Min(minimum, signedDistance);
                maximum = Math.Max(maximum, signedDistance);

                bool knownSolid = sourceDensity > 0f;
                if (knownSolid)
                    solidSamples++;

                ushort material = source.GetMaterialId(
                    globalX, globalY, globalZ, knownSolid);
                if (knownSolid && material == 0)
                    zeroMaterialSolidSamples++;

                ushort flags = source.GetFlags(globalX, globalY, globalZ);
                attributes[index] = material | ((uint)flags << 16);
            }

            pageMinimum[page] = minimum;
            pageMaximum[page] = maximum;
            pageSolidSamples[page] = solidSamples;
            pageZeroMaterialSolidSamples[page] = zeroMaterialSolidSamples;
        });

        int mixedSignPages = 0;
        int mixedSignPagesMissingNeighbour = 0;
        int invalidPageTableEntries = 0;
        long solidSamplesTotal = 0;
        long zeroMaterialSolidSamplesTotal = 0;

        for (int page = 0; page < selectedPages.Length; page++)
        {
            TerrainVolumeBenchTile tile = selectedPages[page];
            int tableIndex = PageTableIndex(tile.X, tile.Y, tile.Z);
            if (pageTable[tableIndex] != (uint)page)
                invalidPageTableEntries++;

            solidSamplesTotal += pageSolidSamples[page];
            zeroMaterialSolidSamplesTotal += pageZeroMaterialSolidSamples[page];

            if (pageMinimum[page] >= 0 || pageMaximum[page] <= 0)
                continue;

            mixedSignPages++;
            bool missingNeighbour = false;
            for (int dz = -1; dz <= 1 && !missingNeighbour; dz++)
            for (int dy = -1; dy <= 1 && !missingNeighbour; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dy == 0 && dz == 0)
                    continue;

                int nx = tile.X + dx;
                int ny = tile.Y + dy;
                int nz = tile.Z + dz;
                if ((uint)nx >= PageCountX ||
                    (uint)ny >= PageCountY ||
                    (uint)nz >= PageCountZ)
                    continue;

                if (pageTable[PageTableIndex(nx, ny, nz)] == uint.MaxValue)
                {
                    missingNeighbour = true;
                    break;
                }
            }

            if (missingNeighbour)
                mixedSignPagesMissingNeighbour++;
        }

        TerrainDiagnostics.Bench(
            $"VOLUME_SNAPSHOT_INTEGRITY sourceVersion={source.Version} " +
            $"pages={selectedPages.Length} pageTableEntries={pageTable.Length} " +
            $"invalidMappings={invalidPageTableEntries} mixedSignPages={mixedSignPages} " +
            $"mixedPagesMissingNeighbour={mixedSignPagesMissingNeighbour} " +
            $"solidSamples={solidSamplesTotal} solidMaterialZero={zeroMaterialSolidSamplesTotal} " +
            $"solidMaterialZeroPct={(solidSamplesTotal == 0 ? 0d : zeroMaterialSolidSamplesTotal * 100d / solidSamplesTotal):0.##}");

        return new TerrainVolumeBenchSnapshot(
            (TerrainVolumeBenchTile[])selectedPages.Clone(),
            pageTable,
            values,
            attributes,
            source.Version);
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
        TerrainLodSelectionSnapshot source,
        TerrainVolumeBenchSnapshot active,
        TerrainSampleBounds[] changedBounds)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(active);
        ArgumentNullException.ThrowIfNull(changedBounds);
        if (changedBounds.Length == 0)
            return TerrainVolumePagePatchBatch.Empty(source.Version);

        // Separate brush bounds avoid turning distant strokes into one enormous
        // rectangular upload/re-sampling area. Each physical page is rebuilt once.
        var dirtyPages = new HashSet<int>();
        var missingPages = new HashSet<int>();
        foreach (TerrainSampleBounds bounds in changedBounds)
        {
            if (bounds.IsEmpty)
                continue;

            int minX = Math.Clamp(bounds.MinX - 1, 0, source.WidthSamples - 1);
            int minY = Math.Clamp(bounds.MinY - 1, 0, source.HeightSamples - 1);
            int minZ = Math.Clamp(bounds.MinZ - 1, 0, source.DepthSamples - 1);
            int maxX = Math.Clamp(bounds.MaxX + 1, 0, source.WidthSamples - 1);
            int maxY = Math.Clamp(bounds.MaxY + 1, 0, source.HeightSamples - 1);
            int maxZ = Math.Clamp(bounds.MaxZ + 1, 0, source.DepthSamples - 1);

            int minPageX = Math.Max(0, minX / BrickSize - active.StartTileXForSnapshot);
            int minPageY = Math.Max(0, minY / BrickSize);
            int minPageZ = Math.Max(0, minZ / BrickSize - active.StartTileZForSnapshot);
            int maxPageX = Math.Min(PageCountX - 1, maxX / BrickSize - active.StartTileXForSnapshot);
            int maxPageY = Math.Min(PageCountY - 1, maxY / BrickSize);
            int maxPageZ = Math.Min(PageCountZ - 1, maxZ / BrickSize - active.StartTileZForSnapshot);

            if (minPageX > maxPageX ||
                minPageY > maxPageY ||
                minPageZ > maxPageZ)
                continue;

            for (int z = minPageZ; z <= maxPageZ; z++)
            for (int y = minPageY; y <= maxPageY; y++)
            for (int x = minPageX; x <= maxPageX; x++)
            {
                uint page = active.PageTable[PageTableIndex(x, y, z)];
                if (page != uint.MaxValue)
                    dirtyPages.Add(checked((int)page));
                else
                    missingPages.Add(EncodePage(x, y, z));
            }
        }

        if (missingPages.Count > 0)
            throw new InvalidOperationException(
                $"SparseBrick edit touches {missingPages.Count} unallocated pages. " +
                "The GPU page table must be expanded before this edit can be committed.");

        if (dirtyPages.Count == 0)
            return TerrainVolumePagePatchBatch.Empty(source.Version);

        int[] pages = dirtyPages.ToArray();
        Array.Sort(pages);
        int sampleCount = checked(pages.Length * ValuesPerBrick);
        var distances = new short[sampleCount];
        var attributes = new uint[sampleCount];

        for (int patch = 0; patch < pages.Length; patch++)
        {
            int pageIndex = pages[patch];
            TerrainVolumeBenchTile tile = active.Tiles[pageIndex];
            int startX = (active.StartTileXForSnapshot + tile.X) * BrickSize;
            int startY = tile.Y * BrickSize;
            int startZ = (active.StartTileZForSnapshot + tile.Z) * BrickSize;
            int destination = patch * ValuesPerBrick;

            for (int z = 0; z < BrickSize; z++)
            for (int y = 0; y < BrickSize; y++)
            for (int x = 0; x < BrickSize; x++)
            {
                int globalX = startX + x;
                int globalY = startY + y;
                int globalZ = startZ + z;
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

        return new TerrainVolumePagePatchBatch(
            source.Version,
            pages,
            distances,
            attributes);
    }

    public void WriteNanoVdbInput(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        using var stream = new FileStream(
            path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            1 << 20,
            FileOptions.SequentialScan);
        using var writer = new BinaryWriter(stream);

        writer.Write(InputMagic);
        writer.Write(1);
        writer.Write(BrickSize);
        writer.Write(StartTileX);
        writer.Write(StartTileZ);
        writer.Write(PageCountX);
        writer.Write(PageCountY);
        writer.Write(PageCountZ);
        writer.Write(Tiles.Length);
        writer.Write(-TerrainWorldData.WorldHalfSizeMeters);
        writer.Write(0f);
        writer.Write(-TerrainWorldData.WorldHalfSizeMeters);
        writer.Write(VoxelSizeMeters);
        writer.Write(DistanceBandMeters);

        for (int page = 0; page < Tiles.Length; page++)
        {
            TerrainVolumeBenchTile tile = Tiles[page];
            writer.Write(tile.X);
            writer.Write(tile.Y);
            writer.Write(tile.Z);

            ReadOnlySpan<short> pageValues = SignedDistanceQ8.AsSpan(
                page * ValuesPerBrick, ValuesPerBrick);
            writer.Write(MemoryMarshal.AsBytes(pageValues));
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

    /// <summary>
    /// SparseBrick treats an absent page as air. Keep every page below the
    /// highest surface/cave page resident, otherwise the lower half of a solid
    /// terrain column is silently converted into air in the GPU field.
    /// </summary>
    internal static ulong IncludeSolidInteriorPages(ulong selectedMask, int tileCountY)
    {
        if (selectedMask == 0UL || tileCountY <= 0)
            return selectedMask;

        int highestSelectedY = BitOperations.Log2(selectedMask);
        ulong solidInterior = TerrainVerticalTileMask.Full(
            Math.Min(tileCountY, highestSelectedY + 1));
        return selectedMask | solidInterior;
    }

    private static void AddPageHalo(HashSet<int> pages, int x, int y, int z)
    {
        if ((uint)x >= PageCountX || (uint)y >= PageCountY || (uint)z >= PageCountZ)
            return;
        pages.Add(EncodePage(x, y, z));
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
    MainMesh,
    SparseBrick,
    NanoVdb
}
