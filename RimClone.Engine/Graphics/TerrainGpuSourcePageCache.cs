using System.Buffers;

using Brutal;

using RimClone.Engine.Terrain;

namespace RimClone.Engine.Graphics;

/// <summary>
/// Persistent GPU store for immutable edited 16^3 source pages.
/// A slot is reusable only after every mesh that can read it has completed its
/// compute submission (or was discarded before submission).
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
    private readonly Stack<uint> _freeSlots = new(CapacityPages);
    private readonly PageVersionKey[] _slotKeys = new PageVersionKey[CapacityPages];
    private readonly int[] _referenceCounts = new int[CapacityPages];

    private TerrainGpuBufferArena.BufferSlice _pageStorage;
    private int _nextSlot;
    private int _activeReferences;
    private bool _disposed;

    private readonly record struct PageVersionKey(uint BlockKey, ulong ContentHash);

    public TerrainGpuBufferArena.BufferSlice PageStorage => _pageStorage;
    public int ResidentPageVersions => _slots.Count;
    public int ActiveReferences => _activeReferences;
    public int FreePageSlots => CapacityPages - _slots.Count;

    public TerrainGpuSourcePageCache(TerrainGpuBufferArena arena)
    {
        ArgumentNullException.ThrowIfNull(arena);
        _arena = arena;
    }

    /// <summary>
    /// Builds the compact per-node lookup table and acquires references to every
    /// immutable page it names. The caller transfers the returned slot lease to
    /// the mesh and releases it only after the mesh's compute use is fence-complete.
    /// </summary>
    public TerrainGpuBufferArena.BufferSlice BuildNodeReferences(
        TerrainTileSnapshot source,
        int pointsPerAxis,
        int minVoxelX,
        int minVoxelY,
        int minVoxelZ,
        int step,
        out uint[]? pageSlots,
        out int pageSlotCount)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(source);
        pageSlots = null;
        pageSlotCount = 0;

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
        uint[]? acquiredSlots = null;
        int acquiredCount = 0;

        try
        {
            acquiredSlots = ArrayPool<uint>.Shared.Rent(pageCount);
            references[0] = checked((uint)pageCount);
            int pageIndex = 0;
            int blocksX = (source.WidthSamples + TerrainGrid.StorageBlockSize - 1) /
                TerrainGrid.StorageBlockSize;
            int blocksY = (source.HeightSamples + TerrainGrid.StorageBlockSize - 1) /
                TerrainGrid.StorageBlockSize;

            // z/y/x order is the ascending order of the packed linear block key,
            // which lets the compute shader binary-search this compact table.
            for (int z = blockMinZ; z <= blockMaxZ; z++)
            for (int y = blockMinY; y <= blockMaxY; y++)
            for (int x = blockMinX; x <= blockMaxX; x++)
            {
                if (!source.TryGetStorageBlock(x, y, z, out TerrainStorageBlock? block) ||
                    block is null)
                    continue;

                uint blockKey = checked((uint)(
                    x + blocksX * (y + blocksY * z)));
                uint pageSlot = AcquirePage(blockKey, block);

                acquiredSlots[acquiredCount++] = pageSlot;
                int headerOffset = 1 + pageIndex * 2;
                references[headerOffset] = blockKey;
                references[headerOffset + 1] = pageSlot;
                pageIndex++;
            }

            if (pageIndex != pageCount)
                throw new InvalidOperationException(
                    "Terrain source pages changed while an immutable snapshot was being referenced.");

            TerrainGpuBufferArena.BufferSlice tableSlice =
                _arena.UploadStorage<uint>(references.AsSpan(0, wordCount));

            pageSlots = acquiredSlots;
            pageSlotCount = acquiredCount;
            acquiredSlots = null;
            return tableSlice;
        }
        catch
        {
            if (acquiredSlots is not null)
            {
                ReleasePageReferences(acquiredSlots, acquiredCount);
                acquiredSlots = null;
            }
            throw;
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(references, clearArray: false);
            if (acquiredSlots is not null)
                ArrayPool<uint>.Shared.Return(acquiredSlots, clearArray: false);
        }
    }

    /// <summary>
    /// Releases a node's lease. A page slot is removed from the version map and
    /// returned to the free stack only when its final mesh reference is gone.
    /// </summary>
    public void ReleasePageReferences(uint[]? pageSlots, int pageSlotCount)
    {
        if (pageSlots is null)
            return;

        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (pageSlotCount < 0 || pageSlotCount > pageSlots.Length)
                throw new ArgumentOutOfRangeException(nameof(pageSlotCount));

            for (int i = 0; i < pageSlotCount; i++)
            {
                uint slot = pageSlots[i];
                if (slot >= (uint)_nextSlot)
                    throw new InvalidOperationException(
                        $"Terrain source-page lease references invalid slot {slot}.");

                int index = checked((int)slot);
                int remaining = --_referenceCounts[index];
                _activeReferences--;
                if (remaining < 0 || _activeReferences < 0)
                    throw new InvalidOperationException(
                        $"Terrain source-page slot {slot} was released more than it was acquired.");

                if (remaining != 0)
                    continue;

                PageVersionKey key = _slotKeys[index];
                if (!_slots.TryGetValue(key, out uint mappedSlot) || mappedSlot != slot)
                    throw new InvalidOperationException(
                        $"Terrain source-page slot {slot} lost its version-map entry.");

                _slots.Remove(key);
                _slotKeys[index] = default;
                _freeSlots.Push(slot);
            }
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(pageSlots, clearArray: false);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        if (_activeReferences != 0 || _slots.Count != 0)
            throw new InvalidOperationException(
                $"Terrain source-page cache disposed with {_activeReferences} active references " +
                $"across {_slots.Count} resident versions.");

        _freeSlots.Clear();
        _disposed = true;
    }

    private uint AcquirePage(uint blockKey, TerrainStorageBlock block)
    {
        var key = new PageVersionKey(blockKey, block.ContentHash);
        if (_slots.TryGetValue(key, out uint existing))
        {
            int index = checked((int)existing);
            int nextReferenceCount = checked(_referenceCounts[index] + 1);
            int nextActiveReferences = checked(_activeReferences + 1);
            _referenceCounts[index] = nextReferenceCount;
            _activeReferences = nextActiveReferences;
            return existing;
        }

        uint slot;
        if (!_freeSlots.TryPop(out slot))
        {
            if (_nextSlot >= CapacityPages)
                throw new InvalidOperationException(
                    "GPU terrain source-page cache has no free slots (" + CapacityPages +
                    " simultaneously referenced immutable page versions).");

            slot = checked((uint)_nextSlot++);
        }

        try
        {
            int nextActiveReferences = checked(_activeReferences + 1);
            UploadPage(slot, block);
            _slots.Add(key, slot);
            int index = checked((int)slot);
            _slotKeys[index] = key;
            _referenceCounts[index] = 1;
            _activeReferences = nextActiveReferences;
            return slot;
        }
        catch
        {
            _freeSlots.Push(slot);
            throw;
        }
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
