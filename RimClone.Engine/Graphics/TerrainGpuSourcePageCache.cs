using System.Buffers;

using Brutal;

using RimClone.Engine.Terrain;

namespace RimClone.Engine.Graphics;

/// <summary>
/// Persistent, append-only GPU cache for immutable edited 16^3 terrain storage pages.
/// CPU packs a storage block only when its (coordinate, ContentHash) version first appears.
/// Per-node payloads contain only sorted block-key/page-slot references.
/// </summary>
internal sealed class TerrainGpuSourcePageCache : IDisposable
{
    private const int PageVoxelCount =
        TerrainGrid.StorageBlockSize * TerrainGrid.StorageBlockSize * TerrainGrid.StorageBlockSize;
    private const int WordsPerVoxel = 3;
    private const int WordsPerPage = PageVoxelCount * WordsPerVoxel;
    private const int CapacityPages = 1024;

    private readonly TerrainGpuBufferArena _arena;
    private readonly Dictionary<PageVersionKey, uint> _slots = new(256);
    private TerrainGpuBufferArena.BufferSlice _pageStorage;
    private int _nextSlot;
    private bool _disposed;

    private readonly record struct PageVersionKey(uint BlockKey, ulong ContentHash);

    public TerrainGpuBufferArena.BufferSlice PageStorage => _pageStorage;
    public int ResidentPageVersions => _nextSlot;

    public TerrainGpuSourcePageCache(TerrainGpuBufferArena arena)
    {
        ArgumentNullException.ThrowIfNull(arena);
        _arena = arena;
    }

    /// <summary>
    /// Builds the small per-node page-reference table. Returns default when the node
    /// intersects no edited storage blocks; page voxel data remains in PageStorage.
    /// </summary>
    public TerrainGpuBufferArena.BufferSlice BuildNodeReferences(
        TerrainTileSnapshot source,
        int pointsPerAxis,
        int minVoxelX,
        int minVoxelY,
        int minVoxelZ,
        int step)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(source);

        source.GetGpuEditPageBounds(
            pointsPerAxis,
            minVoxelX,
            minVoxelY,
            minVoxelZ,
            step,
            out _,
            out _,
            out _,
            out int blockMinX,
            out int blockMinY,
            out int blockMinZ,
            out int blockMaxX,
            out int blockMaxY,
            out int blockMaxZ);

        if (blockMinX > blockMaxX ||
            blockMinY > blockMaxY ||
            blockMinZ > blockMaxZ)
            return default;

        int pageCount = 0;
        for (int z = blockMinZ; z <= blockMaxZ; z++)
        for (int y = blockMinY; y <= blockMaxY; y++)
        for (int x = blockMinX; x <= blockMaxX; x++)
            if (source.TryGetStorageBlock(x, y, z, out _))
                pageCount++;

        if (pageCount == 0)
            return default;

        int wordCount = checked(1 + pageCount * 2);
        uint[] references = ArrayPool<uint>.Shared.Rent(wordCount);
        try
        {
            references[0] = checked((uint)pageCount);
            int pageIndex = 0;
            int blocksX = (source.WidthSamples + TerrainGrid.StorageBlockSize - 1) /
                TerrainGrid.StorageBlockSize;
            int blocksY = (source.HeightSamples + TerrainGrid.StorageBlockSize - 1) /
                TerrainGrid.StorageBlockSize;

            // z/y/x order is the ascending order of the packed linear block key,
            // which lets the compute shader binary-search the compact table.
            for (int z = blockMinZ; z <= blockMaxZ; z++)
            for (int y = blockMinY; y <= blockMaxY; y++)
            for (int x = blockMinX; x <= blockMaxX; x++)
            {
                if (!source.TryGetStorageBlock(x, y, z, out TerrainStorageBlock? block) ||
                    block is null)
                    continue;

                uint blockKey = checked((uint)(
                    x + blocksX * (y + blocksY * z)));
                uint pageSlot = GetOrUploadPage(blockKey, block);
                int headerOffset = 1 + pageIndex * 2;
                references[headerOffset] = blockKey;
                references[headerOffset + 1] = pageSlot;
                pageIndex++;
            }

            if (pageIndex != pageCount)
                throw new InvalidOperationException(
                    "Terrain source pages changed while an immutable snapshot was being referenced.");

            return _arena.UploadStorage<uint>(references.AsSpan(0, wordCount));
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(references, clearArray: false);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _slots.Clear();
        _disposed = true;
    }

    private uint GetOrUploadPage(uint blockKey, TerrainStorageBlock block)
    {
        var key = new PageVersionKey(blockKey, block.ContentHash);
        if (_slots.TryGetValue(key, out uint existing))
            return existing;

        if (_nextSlot >= CapacityPages)
            throw new InvalidOperationException(
                "GPU terrain source-page cache is full (" + CapacityPages +
                " immutable page versions). Increase its capacity only after measuring GPU memory.");

        uint slot = checked((uint)_nextSlot);
        UploadPage(slot, block);
        _slots.Add(key, slot);
        _nextSlot++;
        return slot;
    }

    private void UploadPage(uint slot, TerrainStorageBlock block)
    {
        if (_pageStorage.Segment is null)
        {
            _pageStorage = _arena.AllocateStorage(ByteSize.Of<uint>(
                checked(CapacityPages * WordsPerPage)));
        }

        uint[] packed = ArrayPool<uint>.Shared.Rent(WordsPerPage);
        try
        {
            ReadOnlySpan<short> density = block.Density is null
                ? ReadOnlySpan<short>.Empty
                : block.Density.AsSpan();
            ReadOnlySpan<ushort> materials = block.Materials is null
                ? ReadOnlySpan<ushort>.Empty
                : block.Materials.AsSpan();
            ReadOnlySpan<ushort> flags = block.Flags is null
                ? ReadOnlySpan<ushort>.Empty
                : block.Flags.AsSpan();

            for (int voxel = 0; voxel < PageVoxelCount; voxel++)
            {
                int output = voxel * WordsPerVoxel;
                uint presence = 0;
                uint materialFlags = 0;
                packed[output] = 0;

                if (!density.IsEmpty)
                {
                    packed[output] = unchecked((uint)(int)density[voxel]);
                    presence |= 1u;
                }

                if (!materials.IsEmpty)
                {
                    ushort material = materials[voxel];
                    materialFlags |= material == 0 ? 1u : material;
                    presence |= 2u;
                }

                if (!flags.IsEmpty)
                {
                    materialFlags |= (uint)flags[voxel] << 16;
                    presence |= 4u;
                }

                packed[output + 1] = materialFlags;
                packed[output + 2] = presence;
            }

            ulong offsetBytes = checked((ulong)slot * WordsPerPage * sizeof(uint));
            _arena.UploadStorageAt(
                _pageStorage,
                offsetBytes,
                packed.AsSpan(0, WordsPerPage));
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(packed, clearArray: false);
        }
    }
}
