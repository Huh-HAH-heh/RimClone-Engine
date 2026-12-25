using System.Buffers;

using Brutal;

using RimClone.Engine.Terrain;

namespace RimClone.Engine.Graphics;

/// <summary>
/// GPU-resident edited 16^3 source pages with one global coordinate table per
/// immutable world snapshot. Page payloads are resident only while mesh jobs use them.
/// </summary>
internal sealed class TerrainGpuSourcePageCache : IDisposable
{
    private const int PageVoxelCount =
        TerrainGrid.StorageBlockSize * TerrainGrid.StorageBlockSize * TerrainGrid.StorageBlockSize;
    private const int WordsPerVoxel = 3;
    private const int WordsPerPage = PageVoxelCount * WordsPerVoxel;
    private const int CapacityPages = 1024;
    private const int SlotBits = 10;
    private const uint GenerationMask = (1u << (32 - SlotBits)) - 1u;
    private const int PageTableHeaderWords = 4;
    private const int GenerationWordOffset = CapacityPages * WordsPerPage;
    private const int MaximumIdleTables = 2;

    internal sealed class SourceTable
    {
        internal TerrainLodSelectionSnapshot Snapshot { get; }
        internal TerrainGpuBufferArena.BufferSlice PageTableSlice { get; }
        internal Dictionary<uint, uint> MappedPages { get; } = new();
        internal uint Generation { get; }
        internal int BlocksX { get; }
        internal int BlocksY { get; }
        internal int BlocksZ { get; }
        internal int ReferenceCount { get; set; }
        internal LinkedListNode<SourceTable>? IdleNode { get; set; }

        internal SourceTable(
            TerrainLodSelectionSnapshot snapshot,
            TerrainGpuBufferArena.BufferSlice pageTableSlice,
            uint generation,
            int blocksX,
            int blocksY,
            int blocksZ)
        {
            Snapshot = snapshot;
            PageTableSlice = pageTableSlice;
            Generation = generation;
            BlocksX = blocksX;
            BlocksY = blocksY;
            BlocksZ = blocksZ;
            ReferenceCount = 1;
        }
    }

    private readonly TerrainGpuBufferArena _arena;
    private readonly Dictionary<PageVersionKey, uint> _slots = new(256);
    private readonly Stack<uint> _freeSlots = new(CapacityPages);
    private readonly PageVersionKey[] _slotKeys = new PageVersionKey[CapacityPages];
    private readonly int[] _referenceCounts = new int[CapacityPages];
    private readonly uint[] _slotGenerations = new uint[CapacityPages];
    private readonly Dictionary<TerrainLodSelectionSnapshot, SourceTable> _tables = new();
    private readonly LinkedList<SourceTable> _idleTables = new();

    private TerrainGpuBufferArena.BufferSlice _pageStorage;
    private uint _nextTableGeneration;
    private int _nextSlot;
    private int _activePageReferences;
    private bool _disposed;

    private readonly record struct PageVersionKey(uint BlockKey, ulong ContentHash);

    public TerrainGpuBufferArena.BufferSlice PageStorage => _pageStorage;
    public int ResidentPageVersions => _slots.Count;
    public int ActivePageReferences => _activePageReferences;
    public int SourceTableCount => _tables.Count;
    public int FreePageSlots => CapacityPages - _slots.Count;

    public TerrainGpuSourcePageCache(TerrainGpuBufferArena arena)
    {
        ArgumentNullException.ThrowIfNull(arena);
        _arena = arena;
    }

    /// <summary>
    /// Acquires a global coordinate-to-page table for this immutable source revision.
    /// All LOD nodes using the same snapshot bind the same table buffer.
    /// </summary>
    public SourceTable AcquireSourceTable(TerrainTileSnapshot source)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(source);

        TerrainLodSelectionSnapshot shared =
            source.SharedSource ?? throw new InvalidOperationException(
                "GPU procedural SDF requires a shared immutable LOD source snapshot.");

        if (_tables.TryGetValue(shared, out SourceTable? existing))
        {
            if (existing.IdleNode is not null)
            {
                _idleTables.Remove(existing.IdleNode);
                existing.IdleNode = null;
            }

            existing.ReferenceCount = checked(existing.ReferenceCount + 1);
            return existing;
        }

        SourceTable created = CreateSourceTable(shared);
        try
        {
            _tables.Add(shared, created);
            return created;
        }
        catch
        {
            _arena.FreeAfterUploads(created.PageTableSlice);
            throw;
        }
    }

    /// <summary>
    /// Uploads the immutable page list prepared by a bounded source worker for this
    /// node's SDF samples and halo. No world block lookup occurs on the render thread;
    /// changed table rows are updated in-place and the GPU keeps one global O(1) lookup.
    /// </summary>
    public void AcquireNodePages(
        SourceTable table,
        TerrainTileSnapshot source,
        int pointsPerAxis,
        int minVoxelX,
        int minVoxelY,
        int minVoxelZ,
        int step,
        ReadOnlySpan<TerrainGpuSourcePageRequest> requests,
        out uint[]? pageSlots,
        out int pageSlotCount)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(source);
        if (!ReferenceEquals(source.SharedSource, table.Snapshot))
            throw new InvalidOperationException(
                "A node tried to acquire pages from a different immutable source snapshot.");

        pageSlots = null;
        pageSlotCount = 0;
        if (requests.IsEmpty)
            return;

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
            throw new InvalidOperationException(
                "A source-page request list was produced for an empty node bounds.");

        if ((uint)blockMinX >= (uint)table.BlocksX ||
            (uint)blockMinY >= (uint)table.BlocksY ||
            (uint)blockMinZ >= (uint)table.BlocksZ ||
            (uint)blockMaxX >= (uint)table.BlocksX ||
            (uint)blockMaxY >= (uint)table.BlocksY ||
            (uint)blockMaxZ >= (uint)table.BlocksZ)
            throw new InvalidOperationException(
                "Edited page bounds exceed the GPU source table dimensions.");

        uint[] acquired = ArrayPool<uint>.Shared.Rent(requests.Length);
        uint[] row = ArrayPool<uint>.Shared.Rent(blockMaxX - blockMinX + 1);
        int acquiredCount = 0;
        int requestIndex = 0;
        bool computeReadBarrierRecorded = false;

        try
        {
            for (int z = blockMinZ; z <= blockMaxZ; z++)
            for (int y = blockMinY; y <= blockMaxY; y++)
            {
                bool rowChanged = false;
                int rowStartKey = checked(
                    blockMinX + table.BlocksX * (y + table.BlocksY * z));

                for (int x = blockMinX; x <= blockMaxX; x++)
                {
                    uint key = checked((uint)(
                        x + table.BlocksX * (y + table.BlocksY * z)));
                    int rowIndex = x - blockMinX;

                    if (requestIndex < requests.Length &&
                        requests[requestIndex].BlockKey < key)
                        throw new InvalidOperationException(
                            "Source-page requests are not sorted by their global page-table key.");

                    if (requestIndex < requests.Length &&
                        requests[requestIndex].BlockKey == key)
                    {
                        TerrainStorageBlock block = requests[requestIndex++].Block;
                        uint slot = AcquirePage(key, block, out uint generation);
                        acquired[acquiredCount++] = slot;
                        uint packedPage = (generation << SlotBits) | slot;
                        row[rowIndex] = packedPage;

                        if (!table.MappedPages.TryGetValue(key, out uint existing) ||
                            existing != packedPage)
                            rowChanged = true;
                    }
                    else
                    {
                        row[rowIndex] = 0u;
                        if (table.MappedPages.ContainsKey(key))
                            rowChanged = true;
                    }
                }

                if (!rowChanged)
                    continue;

                ulong offsetBytes = checked(
                    (ulong)(PageTableHeaderWords + rowStartKey) * sizeof(uint));
                _arena.UploadStorageAt(
                    table.PageTableSlice,
                    offsetBytes,
                    row.AsSpan(0, blockMaxX - blockMinX + 1),
                    orderAfterPreviousTransferWrite: true,
                    synchronizePreviousShaderReads: !computeReadBarrierRecorded);
                computeReadBarrierRecorded = true;

                // CPU shadow state changes only after the upload copy was recorded.
                for (int x = blockMinX; x <= blockMaxX; x++)
                {
                    uint key = checked((uint)(
                        x + table.BlocksX * (y + table.BlocksY * z)));
                    uint packedPage = row[x - blockMinX];
                    if (packedPage == 0u)
                        table.MappedPages.Remove(key);
                    else
                        table.MappedPages[key] = packedPage;
                }
            }

            if (requestIndex != requests.Length)
                throw new InvalidOperationException(
                    "Source-page request list contains a key outside the node's SDF/halo bounds.");

            pageSlots = acquired;
            pageSlotCount = acquiredCount;
            acquired = null!;
        }
        catch
        {
            if (acquired is not null)
            {
                uint[] failedLease = acquired;
                acquired = null!;
                ReleasePageReferences(failedLease, acquiredCount);
            }
            throw;
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(row, clearArray: false);
            if (acquired is not null)
                ArrayPool<uint>.Shared.Return(acquired, clearArray: false);
        }
    }

    public void ReleasePageReferences(uint[]? pageSlots, int pageSlotCount)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ReleasePageReferencesInternal(pageSlots, pageSlotCount);
    }

    /// <summary>
    /// Drops a mesh's source-table lease. A zero-reference table stays cached briefly
    /// so later nodes from an unchanged source revision reuse its GPU allocation.
    /// </summary>
    public void ReleaseSourceTable(SourceTable? table)
    {
        if (table is null)
            return;

        ObjectDisposedException.ThrowIf(_disposed, this);
        if (table.ReferenceCount <= 0)
            throw new InvalidOperationException("GPU source table lease was released more than once.");

        table.ReferenceCount--;
        if (table.ReferenceCount != 0 || table.IdleNode is not null)
            return;

        table.IdleNode = _idleTables.AddLast(table);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        foreach (SourceTable table in _tables.Values)
            if (table.ReferenceCount != 0)
                throw new InvalidOperationException(
                    $"GPU source table generation {table.Generation} still has " +
                    $"{table.ReferenceCount} live mesh leases.");

        while (_idleTables.First is not null)
            EvictTable(_idleTables.First.Value);

        if (_slots.Count != 0 || _activePageReferences != 0)
            throw new InvalidOperationException(
                $"GPU source-page cache disposed with {_slots.Count} pages and " +
                $"{_activePageReferences} references still resident.");

        _arena.Free(_pageStorage);
        _pageStorage = default;
        _freeSlots.Clear();
        _disposed = true;
    }

    private SourceTable CreateSourceTable(TerrainLodSelectionSnapshot snapshot)
    {
        int blocksX = checked(
            (snapshot.WidthSamples + TerrainGrid.StorageBlockSize - 1) /
            TerrainGrid.StorageBlockSize);
        int blocksY = checked(
            (snapshot.HeightSamples + TerrainGrid.StorageBlockSize - 1) /
            TerrainGrid.StorageBlockSize);
        int blocksZ = checked(
            (snapshot.DepthSamples + TerrainGrid.StorageBlockSize - 1) /
            TerrainGrid.StorageBlockSize);
        int blockCount = checked(checked(blocksX * blocksY) * blocksZ);
        int tableWordCount = checked(PageTableHeaderWords + blockCount);
        uint tableGeneration = unchecked(++_nextTableGeneration);
        if (tableGeneration == 0)
            tableGeneration = unchecked(++_nextTableGeneration);

        TerrainGpuBufferArena.BufferSlice tableSlice =
            _arena.AllocateStorage(ByteSize.Of<uint>(tableWordCount));
        try
        {
            // Clear the dense lookup on the GPU; transfer only its compact header.
            _arena.FillStorage(tableSlice, 0u);
            Span<uint> header = stackalloc uint[PageTableHeaderWords]
            {
                tableGeneration,
                checked((uint)blocksX),
                checked((uint)blocksY),
                checked((uint)blocksZ)
            };
            _arena.UploadStorageAt(
                tableSlice, 0, header, orderAfterPreviousTransferWrite: true);

            return new SourceTable(
                snapshot,
                tableSlice,
                tableGeneration,
                blocksX,
                blocksY,
                blocksZ);
        }
        catch
        {
            _arena.FreeAfterUploads(tableSlice);
            throw;
        }
    }

    private uint AcquirePage(uint blockKey, TerrainStorageBlock block, out uint generation)
    {
        var key = new PageVersionKey(blockKey, block.ContentHash);
        if (_slots.TryGetValue(key, out uint existing))
        {
            int index = checked((int)existing);
            int nextReferenceCount = checked(_referenceCounts[index] + 1);
            int nextActiveReferences = checked(_activePageReferences + 1);
            _referenceCounts[index] = nextReferenceCount;
            _activePageReferences = nextActiveReferences;
            generation = _slotGenerations[index];
            return existing;
        }

        uint slot;
        if (!_freeSlots.TryPop(out slot))
        {
            if (_nextSlot >= CapacityPages)
                throw new InvalidOperationException(
                    "GPU terrain source-page cache has no free slots (" + CapacityPages +
                    " simultaneously referenced page versions).");

            slot = checked((uint)_nextSlot++);
        }

        try
        {
            int nextActiveReferences = checked(_activePageReferences + 1);
            int index = checked((int)slot);
            uint nextGeneration = (_slotGenerations[index] + 1u) & GenerationMask;
            if (nextGeneration == 0)
                nextGeneration = 1;

            EnsurePageStorage();
            UploadPage(slot, block);
            UploadGeneration(slot, nextGeneration);

            _slots.Add(key, slot);
            _slotKeys[index] = key;
            _slotGenerations[index] = nextGeneration;
            _referenceCounts[index] = 1;
            _activePageReferences = nextActiveReferences;
            generation = nextGeneration;
            return slot;
        }
        catch
        {
            _freeSlots.Push(slot);
            throw;
        }
    }

    private void ReleasePageReferencesInternal(uint[]? pageSlots, int pageSlotCount)
    {
        if (pageSlots is null)
            return;

        try
        {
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
                _activePageReferences--;
                if (remaining < 0 || _activePageReferences < 0)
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

    public void TrimIdleTablesAfterUploads()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // Table slices may still be targeted by recorded fill/copy commands. Evict
        // only after the renderer has observed the upload staging fence as complete.
        if (_arena.PendingCopies != 0)
            return;

        TrimIdleTables();
    }

    private void TrimIdleTables()
    {
        while (_idleTables.Count > MaximumIdleTables)
            EvictTable(_idleTables.First!.Value);
    }

    private void EvictTable(SourceTable table)
    {
        if (table.ReferenceCount != 0)
            throw new InvalidOperationException("Cannot evict a GPU source table with live users.");

        if (table.IdleNode is not null)
        {
            _idleTables.Remove(table.IdleNode);
            table.IdleNode = null;
        }

        _tables.Remove(table.Snapshot);
        _arena.Free(table.PageTableSlice);
        table.MappedPages.Clear();
    }

    private void EnsurePageStorage()
    {
        if (_pageStorage.Segment is null)
        {
            _pageStorage = _arena.AllocateStorage(ByteSize.Of<uint>(
                checked(CapacityPages * WordsPerPage + CapacityPages)));
        }
    }

    private void UploadGeneration(uint slot, uint generation)
    {
        Span<uint> value = stackalloc uint[1] { generation };
        _arena.UploadStorageAt(
            _pageStorage,
            checked((ulong)(GenerationWordOffset + (int)slot) * sizeof(uint)),
            value,
            orderAfterPreviousTransferWrite: true);
    }

    private void UploadPage(uint slot, TerrainStorageBlock block)
    {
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
                packed.AsSpan(0, WordsPerPage),
                orderAfterPreviousTransferWrite: true);
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(packed, clearArray: false);
        }
    }
}
