using System.Numerics;
using System.Runtime.InteropServices;

using Brutal;
using Brutal.Memory;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using RimClone.Engine.Diagnostics;

namespace RimClone.Engine.Graphics;

/// <summary>
/// Persistent device-local vertex/index storage. Brutal owns allocation,
/// partitioning and staging-buffer reuse; this class only schedules terrain copies.
/// All methods are called from the renderer thread.
/// </summary>
internal sealed class TerrainGpuBufferArena : IDisposable
{
    private const ulong DefaultSegmentBytes = 16UL * 1024UL * 1024UL;
    private const ulong MinimumSegmentBytes = 4UL * 1024UL * 1024UL;
    private const ulong MinimumPartitionBytes = 256UL;

    private readonly DeviceEx _device;
    private readonly StagingPool _stagingPool;
    private readonly List<Segment> _segments = new(4);
    private readonly Queue<BufferSlice> _deferredFree = new(128);

    private CommandBuffer _uploadCommandBuffer;
    private bool _recordingUploads;
    private int _pendingCopies;
    private bool _disposed;

    internal readonly record struct BufferSlice(
        Segment Segment,
        BufferPartitionInfo Partition,
        ByteSize DataSize)
    {
        public VkBuffer Buffer => Segment.Buffer.VkBuffer;
        public ByteSize Offset => Partition.BindOffset;
        public ByteSize64 Offset64 => new((ulong)Partition.BindOffset.Bytes);
    }

    internal readonly record struct ChunkAllocation(
        BufferSlice Vertex,
        BufferSlice Index);

    internal sealed class Segment
    {
        public BufferEx Buffer { get; }
        public BinaryTreeBufferPartitioner Partitioner { get; }
        public ulong CapacityBytes { get; }

        public Segment(BufferEx buffer, ulong capacityBytes)
        {
            Buffer = buffer;
            CapacityBytes = capacityBytes;
            Partitioner = new BinaryTreeBufferPartitioner(
                buffer.AsPartition(),
                minElementSize: ByteSize.Of((nuint)MinimumPartitionBytes));
        }
    }

    public TerrainGpuBufferArena(DeviceEx device, Queue queue)
    {
        ArgumentNullException.ThrowIfNull(device);
        _device = device;
        _stagingPool = _device.CreateStagingPool(queue, 2);
    }

    public int SegmentCount => _segments.Count;
    public int PendingCopies => _pendingCopies;

    public long ReservedBytes
    {
        get
        {
            long total = 0;
            foreach (Segment segment in _segments)
                total = checked(total + (long)segment.CapacityBytes);
            return total;
        }
    }

    public long FreeBytes
    {
        get
        {
            long total = 0;
            foreach (Segment segment in _segments)
                total = checked(total + (long)segment.Partitioner.FreeSpace.Bytes);
            return total;
        }
    }

    public int LivePartitions
    {
        get
        {
            int total = 0;
            foreach (Segment segment in _segments)
                total = checked(total + segment.Partitioner.Count);
            return total;
        }
    }

    public BufferSlice AllocateStorage(ByteSize size)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (size.Bytes == 0)
            throw new ArgumentOutOfRangeException(nameof(size));

        foreach (Segment segment in _segments)
        {
            if (TryAllocateSingle(segment, size, out BufferSlice existing))
                return existing;
        }

        ulong minimumSegmentBytes = Math.Max(
            MinimumSegmentBytes, RoundUpPowerOfTwo((ulong)size.Bytes));
        Segment owner = CreateSegment(
            GetRequiredSegmentBytes(size), minimumSegmentBytes);
        if (!TryAllocateSingle(owner, size, out BufferSlice slice))
            throw new OutOfMemoryException(
                $"Terrain GPU arena segment ({owner.CapacityBytes} bytes) could not fit storage range.");
        return slice;
    }

    public BufferSlice UploadStorage<T>(ReadOnlySpan<T> source)
        where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (source.IsEmpty)
            throw new ArgumentException("An empty storage upload is not valid.", nameof(source));

        ByteSize size = ByteSize.Of((nuint)checked(source.Length * System.Runtime.CompilerServices.Unsafe.SizeOf<T>()));
        BufferSlice slice = AllocateStorage(size);
        try
        {
            BufferEx staging = CreateStagingBuffer(source);
            CommandBuffer commandBuffer = GetUploadCommandBuffer();
            RecordCopy(commandBuffer, staging, slice, size);
            return slice;
        }
        catch
        {
            Free(slice);
            throw;
        }
    }

    public void FillStorage(BufferSlice destination, uint value = 0u)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (destination.Segment is null)
            throw new ArgumentException("The destination storage slice is not allocated.", nameof(destination));

        ulong offset = (ulong)destination.Offset.Bytes;
        ulong size = (ulong)destination.DataSize.Bytes;
        if ((offset & 3UL) != 0 || size == 0 || (size & 3UL) != 0)
            throw new ArgumentOutOfRangeException(nameof(destination));

        CommandBuffer commandBuffer = GetUploadCommandBuffer();
        unsafe
        {
            commandBuffer.PInvoke.vkCmdFillBuffer.Invoke(
                commandBuffer.Handle,
                destination.Buffer,
                destination.Offset64,
                new ByteSize64(size),
                unchecked((int)value));
        }
        _pendingCopies++;

        VkBufferMemoryBarrier fillToUpload = new()
        {
            SrcAccessMask = VkAccessFlags.TransferWriteBit,
            DstAccessMask = VkAccessFlags.TransferWriteBit,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Buffer = destination.Buffer,
            Offset = destination.Offset,
            Size = destination.DataSize
        };
        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.TransferBit,
            VkPipelineStageFlags.TransferBit,
            VkDependencyFlags.None,
            [],
            [fillToUpload],
            []);
    }

    public void UploadStorageAt<T>(
        BufferSlice destination,
        ulong destinationOffsetBytes,
        ReadOnlySpan<T> source,
        bool orderAfterPreviousTransferWrite = false,
        bool synchronizePreviousShaderReads = false)
        where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (destination.Segment is null)
            throw new ArgumentException("The destination storage slice is not allocated.", nameof(destination));
        if (source.IsEmpty)
            throw new ArgumentException("An empty storage upload is not valid.", nameof(source));

        ByteSize size = ByteSize.Of((nuint)checked(
            source.Length * System.Runtime.CompilerServices.Unsafe.SizeOf<T>()));
        ulong alignedSize = (ulong)AlignCopySize(size).Bytes;
        ulong destinationSize = (ulong)destination.DataSize.Bytes;
        if ((destinationOffsetBytes & 3UL) != 0 ||
            destinationOffsetBytes > destinationSize ||
            alignedSize > destinationSize - destinationOffsetBytes)
            throw new ArgumentOutOfRangeException(nameof(destinationOffsetBytes));

        BufferEx staging = CreateStagingBuffer(source);
        CommandBuffer commandBuffer = GetUploadCommandBuffer();
        if (synchronizePreviousShaderReads)
        {
            var shaderReadToTransferWrite = new VkBufferMemoryBarrier
            {
                SrcAccessMask = VkAccessFlags.ShaderReadBit,
                DstAccessMask = VkAccessFlags.TransferWriteBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = destination.Buffer,
                Offset = destination.Offset,
                Size = destination.DataSize
            };
            commandBuffer.PipelineBarrier(
                VkPipelineStageFlags.ComputeShaderBit,
                VkPipelineStageFlags.TransferBit,
                VkDependencyFlags.None,
                [],
                [shaderReadToTransferWrite],
                []);
        }
        if (orderAfterPreviousTransferWrite)
        {
            ulong destinationOffset = checked(
                (ulong)destination.Offset.Bytes + destinationOffsetBytes);
            var transferWrite = new VkBufferMemoryBarrier
            {
                SrcAccessMask = VkAccessFlags.TransferWriteBit,
                DstAccessMask = VkAccessFlags.TransferWriteBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = destination.Buffer,
                Offset = ByteSize.Of((nuint)destinationOffset),
                Size = AlignCopySize(size)
            };
            commandBuffer.PipelineBarrier(
                VkPipelineStageFlags.TransferBit,
                VkPipelineStageFlags.TransferBit,
                VkDependencyFlags.None,
                [],
                [transferWrite],
                []);
        }
        RecordCopy(commandBuffer, staging, destination, destinationOffsetBytes, size);
    }

    public ChunkAllocation Upload(TerrainGpuMeshData mesh)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(mesh);

        if (mesh.Vertices.Length == 0 || mesh.IndexCount == 0)
            throw new ArgumentException("An empty terrain mesh cannot be uploaded.", nameof(mesh));

        ByteSize vertexSize = ByteSize.Of(mesh.Vertices);
        ByteSize indexSize = mesh.Indices16 is not null
            ? ByteSize.Of(mesh.Indices16)
            : ByteSize.Of(mesh.Indices32!);

        Segment? owner = null;
        ChunkAllocation allocation = default;
        foreach (Segment segment in _segments)
        {
            if (!TryAllocateChunk(segment, vertexSize, indexSize, out allocation))
                continue;

            owner = segment;
            break;
        }

        if (owner is null)
        {
            ulong minimumSegmentBytes = Math.Max(
                MinimumSegmentBytes,
                RoundUpPowerOfTwo(checked(
                    RoundUpPowerOfTwo((ulong)vertexSize.Bytes) +
                    RoundUpPowerOfTwo((ulong)indexSize.Bytes))));
            owner = CreateSegment(
                GetRequiredSegmentBytes(vertexSize, indexSize),
                minimumSegmentBytes);
            if (!TryAllocateChunk(owner, vertexSize, indexSize, out allocation))
                throw new OutOfMemoryException(
                    $"Terrain arena segment ({owner.CapacityBytes} bytes) could not fit vertex/index ranges.");
        }

        try
        {
            // StagingPool copies the source spans into reusable host-visible buffers.
            // No CPU mapping or per-chunk device-local allocation is retained.
            BufferEx vertexStaging = CreateStagingBuffer(mesh.Vertices);

            BufferEx indexStaging;
            if (mesh.Indices16 is ushort[] indices16)
                indexStaging = CreateStagingBuffer(indices16);
            else
                indexStaging = CreateStagingBuffer(mesh.Indices32!);

            CommandBuffer commandBuffer = GetUploadCommandBuffer();
            RecordCopy(commandBuffer, vertexStaging, allocation.Vertex, vertexSize);
            RecordCopy(commandBuffer, indexStaging, allocation.Index, indexSize);
            return allocation;
        }
        catch
        {
            Free(allocation.Vertex);
            Free(allocation.Index);
            throw;
        }
    }

    public BufferSlice UploadIndices(TerrainGpuIndexData indices)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (indices.Count == 0)
            throw new ArgumentException("An empty index buffer cannot be uploaded.", nameof(indices));

        ByteSize size = indices.Indices16 is ushort[] indices16
            ? ByteSize.Of(indices16)
            : ByteSize.Of(indices.Indices32!);

        Segment? owner = null;
        BufferSlice slice = default;
        foreach (Segment segment in _segments)
        {
            if (!TryAllocateSingle(segment, size, out slice))
                continue;

            owner = segment;
            break;
        }

        owner ??= CreateSegment(
            GetRequiredSegmentBytes(size),
            Math.Max(MinimumSegmentBytes, RoundUpPowerOfTwo((ulong)size.Bytes)));
        if (slice.Segment is null && !TryAllocateSingle(owner, size, out slice))
            throw new OutOfMemoryException(
                $"Terrain arena segment ({owner.CapacityBytes} bytes) could not fit index range.");

        try
        {
            BufferEx staging;
            if (indices.Indices16 is ushort[] data16)
                staging = CreateStagingBuffer(data16);
            else
                staging = CreateStagingBuffer(indices.Indices32!);

            CommandBuffer commandBuffer = GetUploadCommandBuffer();
            RecordCopy(commandBuffer, staging, slice, size);
            return slice;
        }
        catch
        {
            Free(slice);
            throw;
        }
    }

    public void Free(BufferSlice slice)
    {
        if (slice.Segment is null)
            return;

        slice.Partition.Free();
    }

    /// <summary>
    /// Defers recycling a slice that may still be the target of a staging upload.
    /// The slice returns to the partitioner only after all submitted transfers have
    /// completed and no unsubmitted upload command still references it.
    /// </summary>
    public void FreeAfterUploads(BufferSlice slice)
    {
        if (slice.Segment is null)
            return;

        _deferredFree.Enqueue(slice);
    }

    /// <summary>
    /// Submits all copies recorded since the previous frame. The caller places a
    /// transfer-to-consumer barrier in the graphics command buffer before drawing.
    /// </summary>
    public bool SubmitPendingUploads()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_recordingUploads || _pendingCopies == 0)
            return false;

        _uploadCommandBuffer.End();
        _stagingPool.Submit();
        _uploadCommandBuffer = default;
        _recordingUploads = false;
        _pendingCopies = 0;
        return true;
    }

    /// <summary>Non-blocking staging/fence reclamation.</summary>
    public bool Poll()
    {
        if (_disposed)
            return false;

        bool completed = _stagingPool.WaitFor(0);
        if (completed && _pendingCopies == 0)
        {
            DrainDeferredFrees();
            TrimEmptySegments();
        }
        return completed;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        SubmitPendingUploads();
        _stagingPool.Dispose();
        DrainDeferredFrees();
        foreach (Segment segment in _segments)
            segment.Buffer.Dispose();
        _segments.Clear();
        _disposed = true;
    }

    private void DrainDeferredFrees()
    {
        while (_deferredFree.TryDequeue(out BufferSlice slice))
            slice.Partition.Free();
    }

    // A segment is released only after every partition has been returned and
    // the staging pool confirms that no upload can still reference its buffer.
    // Keep the smallest empty segment warm; do not pin an oversized first allocation.
    private void TrimEmptySegments()
    {
        int warmIndex = -1;
        ulong warmCapacity = ulong.MaxValue;
        for (int i = 0; i < _segments.Count; i++)
        {
            Segment segment = _segments[i];
            if (segment.Partitioner.Count != 0 ||
                (ulong)segment.Partitioner.FreeSpace.Bytes != segment.CapacityBytes)
                continue;

            if (segment.CapacityBytes < warmCapacity)
            {
                warmIndex = i;
                warmCapacity = segment.CapacityBytes;
            }
        }

        for (int i = _segments.Count - 1; i >= 0; i--)
        {
            if (i == warmIndex)
                continue;

            Segment segment = _segments[i];
            if (segment.Partitioner.Count != 0 ||
                (ulong)segment.Partitioner.FreeSpace.Bytes != segment.CapacityBytes)
                continue;

            segment.Buffer.Dispose();
            _segments.RemoveAt(i);
            TerrainDiagnostics.Gpu(
                $"GPU_ARENA_SEGMENT_RELEASED capacityMiB={segment.CapacityBytes / 1048576d:0.##} " +
                $"remainingSegments={_segments.Count} reservedMiB={ReservedBytes / 1048576d:0.##}");
        }
    }

    private CommandBuffer GetUploadCommandBuffer()
    {
        if (_recordingUploads)
            return _uploadCommandBuffer;

        _uploadCommandBuffer = _stagingPool.NextCommandBuffer();
        _uploadCommandBuffer.Begin(new VkCommandBufferBeginInfo
        {
            Flags = VkCommandBufferUsageFlags.OneTimeSubmitBit
        });
        _recordingUploads = true;
        return _uploadCommandBuffer;
    }

    private void RecordCopy(
        CommandBuffer commandBuffer,
        BufferEx staging,
        BufferSlice destination,
        ByteSize size) =>
        RecordCopy(commandBuffer, staging, destination, 0, size);

    private void RecordCopy(
        CommandBuffer commandBuffer,
        BufferEx staging,
        BufferSlice destination,
        ulong destinationOffsetBytes,
        ByteSize size)
    {
        ulong destinationOffset = checked(
            (ulong)destination.Offset.Bytes + destinationOffsetBytes);
        commandBuffer.CopyBuffer(
            staging.VkBuffer,
            destination.Buffer,
            new VkBufferCopy
            {
                SrcOffset = ByteSize.Zero,
                DstOffset = ByteSize.Of((nuint)destinationOffset),
                Size = AlignCopySize(size)
            });
        _pendingCopies++;
    }

    private BufferEx CreateStagingBuffer<T>(T[] source)
        where T : unmanaged =>
        CreateStagingBuffer<T>(source.AsSpan());

    private BufferEx CreateStagingBuffer<T>(ReadOnlySpan<T> source)
        where T : unmanaged
    {
        ReadOnlySpan<byte> sourceBytes = MemoryMarshal.AsBytes(source);
        int alignedSize = checked((sourceBytes.Length + 3) & ~3);
        BufferEx staging = _stagingPool.AddStagingBuffer(
            ByteSize.Of((nuint)alignedSize));

        using (var mapped = staging.Map())
        {
            Span<byte> destination = mapped.AsSpan<byte>();
            sourceBytes.CopyTo(destination);
            destination[sourceBytes.Length..alignedSize].Clear();
        }

        return staging;
    }

    private static ByteSize AlignCopySize(ByteSize size)
    {
        ulong bytes = (ulong)size.Bytes;
        ulong aligned = checked((bytes + 3UL) & ~3UL);
        return ByteSize.Of((nuint)aligned);
    }

    private bool TryAllocateChunk(
        Segment segment,
        ByteSize vertexSize,
        ByteSize indexSize,
        out ChunkAllocation allocation)
    {
        allocation = default;
        if (!segment.Partitioner.TryCreatePartition(
                new BufferPartitionInfo.CreateInfo(vertexSize),
                out BufferPartitionInfo vertexPartition))
            return false;

        if (!segment.Partitioner.TryCreatePartition(
                new BufferPartitionInfo.CreateInfo(indexSize),
                out BufferPartitionInfo indexPartition))
        {
            vertexPartition.Free();
            return false;
        }

        allocation = new ChunkAllocation(
            new BufferSlice(segment, vertexPartition, vertexSize),
            new BufferSlice(segment, indexPartition, indexSize));
        return true;
    }

    private bool TryAllocateSingle(
        Segment segment,
        ByteSize size,
        out BufferSlice slice)
    {
        if (!segment.Partitioner.TryCreatePartition(
                new BufferPartitionInfo.CreateInfo(size),
                out BufferPartitionInfo partition))
        {
            slice = default;
            return false;
        }

        slice = new BufferSlice(segment, partition, size);
        return true;
    }

    private Segment CreateSegment(
        ulong capacityBytes,
        ulong minimumCapacityBytes)
    {
        if (minimumCapacityBytes < MinimumSegmentBytes ||
            (minimumCapacityBytes & (minimumCapacityBytes - 1UL)) != 0 ||
            capacityBytes < minimumCapacityBytes)
            throw new ArgumentOutOfRangeException(nameof(minimumCapacityBytes));

        ulong candidateBytes = capacityBytes;
        while (true)
        {
            BufferEx buffer;
            try
            {
                buffer = _device.CreateBuffer(new BufferEx.CreateInfo
                {
                    Name = $"TerrainGpuArena[{_segments.Count}]",
                    BufferSize = ByteSize.Of((nuint)candidateBytes),
                    BufferUsage =
                        VkBufferUsageFlags.TransferSrcBit |
                        VkBufferUsageFlags.TransferDstBit |
                        VkBufferUsageFlags.VertexBufferBit |
                        VkBufferUsageFlags.IndexBufferBit |
                        VkBufferUsageFlags.StorageBufferBit |
                        VkBufferUsageFlags.IndirectBufferBit,
                    AllocPreference = MemoryPreference.PreferGpu
                });
            }
            catch (Exception exception)
            {
                TerrainDiagnostics.Gpu(
                    $"GPU_ARENA_ALLOC_RETRY requestMiB={candidateBytes / 1048576d:0.##} " +
                    $"minimumMiB={minimumCapacityBytes / 1048576d:0.##} " +
                    $"reservedMiB={ReservedBytes / 1048576d:0.##} " +
                    $"freeMiB={FreeBytes / 1048576d:0.##} segments={_segments.Count} " +
                    $"partitions={LivePartitions} type={exception.GetType().Name}");

                if (candidateBytes == minimumCapacityBytes)
                {
                    TerrainDiagnostics.Gpu(
                        $"GPU_ARENA_ALLOC_FAILED minimumMiB={minimumCapacityBytes / 1048576d:0.##} " +
                        $"reservedMiB={ReservedBytes / 1048576d:0.##} " +
                        $"freeMiB={FreeBytes / 1048576d:0.##} segments={_segments.Count} " +
                        $"partitions={LivePartitions} type={exception.GetType().Name} " +
                        $"message={exception.Message}");
                    throw;
                }

                candidateBytes = Math.Max(
                    minimumCapacityBytes,
                    candidateBytes >> 1);
                continue;
            }

            try
            {
                var segment = new Segment(buffer, candidateBytes);
                _segments.Add(segment);
                TerrainDiagnostics.Gpu(
                    $"GPU_ARENA_SEGMENT_CREATED capacityMiB={candidateBytes / 1048576d:0.##} " +
                    $"segments={_segments.Count} reservedMiB={ReservedBytes / 1048576d:0.##}");
                return segment;
            }
            catch
            {
                buffer.Dispose();
                throw;
            }
        }
    }

    private static ulong GetRequiredSegmentBytes(ByteSize vertexSize, ByteSize indexSize)
    {
        ulong vertexBlock = RoundUpPowerOfTwo((ulong)vertexSize.Bytes);
        ulong indexBlock = RoundUpPowerOfTwo((ulong)indexSize.Bytes);
        ulong required = checked(vertexBlock + indexBlock);
        return Math.Max(DefaultSegmentBytes, RoundUpPowerOfTwo(required));
    }

    private static ulong GetRequiredSegmentBytes(ByteSize size) =>
        Math.Max(DefaultSegmentBytes, RoundUpPowerOfTwo(RoundUpPowerOfTwo((ulong)size.Bytes)));

    private static ulong RoundUpPowerOfTwo(ulong value)
    {
        if (value <= 1)
            return 1;

        ulong result = BitOperations.RoundUpToPowerOf2(value);
        if (result == 0)
            throw new OutOfMemoryException("Terrain GPU arena allocation size overflowed.");
        return result;
    }
}
