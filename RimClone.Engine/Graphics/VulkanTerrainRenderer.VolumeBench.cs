using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

using Brutal;
using Brutal.Memory;
using Brutal.ShaderCApi;
using Brutal.Strings;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;

using RimClone.Engine.Diagnostics;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.Graphics;

internal sealed unsafe partial class VulkanTerrainRenderer
{
    private VkBuffer _benchPageTableBuffer;
    private VmaAllocation _benchPageTableAllocation;
    private bool _benchPageTableCreated;

    private VkBuffer _benchDistanceBuffer;
    private VmaAllocation _benchDistanceAllocation;
    private bool _benchDistanceCreated;

    private VkBuffer _benchAttributesBuffer;
    private VmaAllocation _benchAttributesAllocation;
    private bool _benchAttributesCreated;

    private VkBuffer _benchNanoVdbBuffer;
    private VmaAllocation _benchNanoVdbAllocation;
    private bool _benchNanoVdbCreated;

    private VkDescriptorSetLayout _benchDescriptorSetLayout;
    private VkDescriptorPool _benchDescriptorPool;
    private VkDescriptorSet _benchDescriptorSet;
    private VkPipelineLayout _benchPipelineLayout;
    private VkPipeline _benchSparsePipeline;
    private VkPipeline _benchNanoVdbPipeline;

    private bool _benchDescriptorSetLayoutCreated;
    private bool _benchDescriptorPoolCreated;
    private bool _benchPipelineLayoutCreated;
    private bool _benchSparsePipelineCreated;
    private bool _benchNanoVdbPipelineCreated;
    private bool _benchStorageReady;

    private Vector3 _benchBoundsMin;
    private Vector3 _benchBoundsMax;
    private long _benchSourceVersion = -1;
    private long _benchGpuBytes;
    private int _benchPageCount;
    private long _benchNanoVdbBytes;
    private string _benchNanoStatus = "Not initialized: shared terrain snapshot has not been created";

    private const int TerrainEditMarkerCapacity = 12;
    private const int TerrainEditMarkerHeaderVectors = 1;
    private const int TerrainEditMarkerVectorsPerMarker = 3;
    private const int TerrainEditMarkerBytes =
        (TerrainEditMarkerHeaderVectors +
         TerrainEditMarkerCapacity * TerrainEditMarkerVectorsPerMarker) * 4 * sizeof(float);

    private readonly Queue<PendingSparsePageUpload> _pendingSparsePageUploads = new();
    private readonly Queue<PendingSparseMarkerUpload> _pendingSparseMarkerUploads = new();
    private int _lastLoggedVolumeBackend = int.MinValue;
    private int _lastLoggedVolumeUnavailableMode = int.MinValue;
    private int _lastLoggedVolumeDebugFlags = -1;

    private readonly record struct PendingSparseMarkerUpload(
        VkBuffer Staging,
        VmaAllocation Allocation);

    private readonly record struct PendingSparsePageUpload(
        VkBuffer DistanceStaging,
        VmaAllocation DistanceAllocation,
        VkBuffer AttributeStaging,
        VmaAllocation AttributeAllocation,
        VkBufferCopy[] DistanceCopies,
        VkBufferCopy[] AttributeCopies,
        int PageCount,
        long SourceVersion);

    public bool TerrainBenchSparseReady => _benchStorageReady && _benchSparsePipelineCreated;
    public bool TerrainBenchNanoReady => _benchStorageReady && _benchNanoVdbPipelineCreated;
    public bool TerrainBenchShaderFloat64Supported => _shaderFloat64Supported;
    public long TerrainBenchGpuBytes => _benchGpuBytes + _benchNanoVdbBytes;
    public long TerrainBenchSourceVersion => _benchSourceVersion;
    public string TerrainBenchNanoStatus => _benchNanoStatus;

    /// <summary>
    /// Queues changed 8^3 pages for transfer into the persistent Sparse Brick SSBOs.
    /// Staging allocations survive until the frame fence for the copy has completed.
    /// </summary>
    public void QueueTerrainVolumePageUpdates(TerrainVolumePagePatchBatch batch)
    {
        if (!_benchStorageReady)
            throw new InvalidOperationException("Sparse Brick storage is not initialized.");
        if (batch.PageCount == 0)
            return;
        if (batch.SourceVersion <= _benchSourceVersion)
            return;

        int expectedSamples = checked(batch.PageCount * TerrainVolumeBenchSnapshot.ValuesPerBrick);
        if (batch.SignedDistanceQ8.Length != expectedSamples ||
            batch.MaterialFlags.Length != expectedSamples)
            throw new ArgumentException("Sparse page patch payload has an invalid sample count.", nameof(batch));

        const int samplesPerPage = TerrainVolumeBenchSnapshot.ValuesPerBrick;
        int distanceBytesPerPage = checked(samplesPerPage * sizeof(short));
        int attributeBytesPerPage = checked(samplesPerPage * sizeof(uint));

        VkBuffer distanceStaging = CreateSparseUpdateStagingBuffer(
            MemoryMarshal.AsBytes(batch.SignedDistanceQ8.AsSpan()),
            out VmaAllocation distanceAllocation);
        VkBuffer attributeStaging = default;
        VmaAllocation attributeAllocation = default;
        bool attributeStagingCreated = false;
        try
        {
            attributeStaging = CreateSparseUpdateStagingBuffer(
                MemoryMarshal.AsBytes(batch.MaterialFlags.AsSpan()),
                out attributeAllocation);
            attributeStagingCreated = true;

            var distanceCopies = new VkBufferCopy[batch.PageCount];
            var attributeCopies = new VkBufferCopy[batch.PageCount];
            for (int i = 0; i < batch.PageCount; i++)
            {
                int page = batch.PageIndices[i];
                if ((uint)page >= (uint)_benchPageCount)
                    throw new ArgumentOutOfRangeException(nameof(batch), "Sparse page index is outside the active page table.");

                distanceCopies[i] = new VkBufferCopy
                {
                    SrcOffset = ByteSize.Of(checked(i * distanceBytesPerPage)),
                    DstOffset = ByteSize.Of(checked(page * distanceBytesPerPage)),
                    Size = ByteSize.Of(distanceBytesPerPage)
                };
                attributeCopies[i] = new VkBufferCopy
                {
                    SrcOffset = ByteSize.Of(checked(i * attributeBytesPerPage)),
                    DstOffset = ByteSize.Of(checked(page * attributeBytesPerPage)),
                    Size = ByteSize.Of(attributeBytesPerPage)
                };
            }

            _pendingSparsePageUploads.Enqueue(new PendingSparsePageUpload(
                distanceStaging,
                distanceAllocation,
                attributeStaging,
                attributeAllocation,
                distanceCopies,
                attributeCopies,
                batch.PageCount,
                batch.SourceVersion));
            _benchSourceVersion = batch.SourceVersion;

            TerrainDiagnostics.Bench(
                $"SPARSE_EDIT_UPLOAD_QUEUED version={batch.SourceVersion} pages={batch.PageCount} " +
                $"distanceBytes={batch.SignedDistanceQ8.Length * sizeof(short):N0} " +
                $"attributeBytes={batch.MaterialFlags.Length * sizeof(uint):N0}");
        }
        catch
        {
            _allocator.DestroyBuffer(distanceStaging, distanceAllocation);
            if (attributeStagingCreated)
                _allocator.DestroyBuffer(attributeStaging, attributeAllocation);
            throw;
        }
    }

    public void QueueTerrainVolumeMarkerUpdates(
        ReadOnlySpan<TerrainEditMarker> markers,
        Vector3 worldOrigin,
        float sampleSpacingMeters)
    {
        if (!_benchStorageReady)
            throw new InvalidOperationException("Sparse Brick storage is not initialized.");
        if (markers.Length > TerrainEditMarkerCapacity)
            markers = markers[^TerrainEditMarkerCapacity..];

        Span<float> packed = stackalloc float[
            (TerrainEditMarkerHeaderVectors +
             TerrainEditMarkerCapacity * TerrainEditMarkerVectorsPerMarker) * 4];
        packed.Clear();
        packed[0] = markers.Length;

        for (int i = 0; i < markers.Length; i++)
        {
            TerrainEditMarker marker = markers[i];
            int offset = (TerrainEditMarkerHeaderVectors +
                          i * TerrainEditMarkerVectorsPerMarker) * 4;
            packed[offset] = marker.Center.X;
            packed[offset + 1] = marker.Center.Y;
            packed[offset + 2] = marker.Center.Z;
            packed[offset + 3] = marker.RadiusMeters;

            TerrainSampleBounds bounds = marker.ChangedBounds;
            packed[offset + 4] = worldOrigin.X + bounds.MinX * sampleSpacingMeters;
            packed[offset + 5] = worldOrigin.Y + bounds.MinY * sampleSpacingMeters;
            packed[offset + 6] = worldOrigin.Z + bounds.MinZ * sampleSpacingMeters;
            packed[offset + 8] = worldOrigin.X + bounds.MaxX * sampleSpacingMeters;
            packed[offset + 9] = worldOrigin.Y + bounds.MaxY * sampleSpacingMeters;
            packed[offset + 10] = worldOrigin.Z + bounds.MaxZ * sampleSpacingMeters;
        }

        VkBuffer staging = CreateSparseUpdateStagingBuffer(
            MemoryMarshal.AsBytes(packed),
            out VmaAllocation allocation);
        _pendingSparseMarkerUploads.Enqueue(new PendingSparseMarkerUpload(staging, allocation));
        TerrainDiagnostics.Bench(
            $"SPARSE_MARKERS_QUEUED count={markers.Length} bytes={TerrainEditMarkerBytes}");
    }

    private VkBuffer CreateSparseUpdateStagingBuffer(
        ReadOnlySpan<byte> data,
        out VmaAllocation allocation)
    {
        if (data.IsEmpty)
            throw new ArgumentException("Sparse update payload cannot be empty.", nameof(data));

        ByteSize size = ByteSize.Of(data.Length);
        VkResult result = _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = size,
                Usage = VkBufferUsageFlags.TransferSrcBit,
                SharingMode = VkSharingMode.Exclusive
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit |
                        VmaAllocationCreateFlags.MappedBit
            },
            out VkBuffer buffer,
            out allocation,
            out VmaAllocationInfo info);

        if (result != VkResult.Success)
            throw new InvalidOperationException($"Sparse page staging allocation failed: {result}.");
        if (info.PMappedData == null)
        {
            _allocator.DestroyBuffer(buffer, allocation);
            allocation = default;
            throw new InvalidOperationException("Sparse page staging allocation is not mapped.");
        }

        data.CopyTo(new Span<byte>((void*)info.PMappedData, data.Length));
        _allocator.FlushAllocation(allocation, ByteSize.Zero, size);
        return buffer;
    }

    private void RecordPendingSparsePageUploads(FrameContext frame)
    {
        if (_pendingSparsePageUploads.Count == 0 &&
            _pendingSparseMarkerUploads.Count == 0)
            return;

        int uploadCount = 0;
        int uploadedPages = 0;
        bool uploadMarkers = _pendingSparseMarkerUploads.Count > 0;

        VkBufferMemoryBarrier* destinationReadBarriers = stackalloc VkBufferMemoryBarrier[3];
        destinationReadBarriers[0] = new VkBufferMemoryBarrier
        {
            SrcAccessMask = VkAccessFlags.ShaderReadBit,
            DstAccessMask = VkAccessFlags.TransferWriteBit,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Buffer = _benchDistanceBuffer,
            Offset = ByteSize.Zero,
            Size = _benchDistanceSize
        };
        destinationReadBarriers[1] = new VkBufferMemoryBarrier
        {
            SrcAccessMask = VkAccessFlags.ShaderReadBit,
            DstAccessMask = VkAccessFlags.TransferWriteBit,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Buffer = _benchAttributesBuffer,
            Offset = ByteSize.Zero,
            Size = _benchAttributesSize
        };
        int destinationBarrierCount = 2;
        if (uploadMarkers)
        {
            destinationReadBarriers[2] = new VkBufferMemoryBarrier
            {
                SrcAccessMask = VkAccessFlags.ShaderReadBit,
                DstAccessMask = VkAccessFlags.TransferWriteBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = _benchNanoVdbBuffer,
                Offset = ByteSize.Zero,
                Size = _benchNanoVdbSize
            };
            destinationBarrierCount++;
        }
        _commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.FragmentShaderBit,
            VkPipelineStageFlags.TransferBit,
            VkDependencyFlags.None,
            [],
            new ReadOnlySpan<VkBufferMemoryBarrier>(destinationReadBarriers, destinationBarrierCount),
            []);

        VkBufferMemoryBarrier* hostBarriers = stackalloc VkBufferMemoryBarrier[2];
        while (_pendingSparsePageUploads.Count > 0)
        {
            PendingSparsePageUpload upload = _pendingSparsePageUploads.Dequeue();
            hostBarriers[0] = new VkBufferMemoryBarrier
            {
                SrcAccessMask = VkAccessFlags.HostWriteBit,
                DstAccessMask = VkAccessFlags.TransferReadBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = upload.DistanceStaging,
                Offset = ByteSize.Zero,
                Size = ByteSize.Of(upload.PageCount * TerrainVolumeBenchSnapshot.ValuesPerBrick * sizeof(short))
            };
            hostBarriers[1] = new VkBufferMemoryBarrier
            {
                SrcAccessMask = VkAccessFlags.HostWriteBit,
                DstAccessMask = VkAccessFlags.TransferReadBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = upload.AttributeStaging,
                Offset = ByteSize.Zero,
                Size = ByteSize.Of(upload.PageCount * TerrainVolumeBenchSnapshot.ValuesPerBrick * sizeof(uint))
            };
            _commandBuffer.PipelineBarrier(
                VkPipelineStageFlags.HostBit,
                VkPipelineStageFlags.TransferBit,
                VkDependencyFlags.None,
                [],
                new ReadOnlySpan<VkBufferMemoryBarrier>(hostBarriers, 2),
                []);

            _commandBuffer.CopyBuffer(
                upload.DistanceStaging,
                _benchDistanceBuffer,
                upload.DistanceCopies);
            _commandBuffer.CopyBuffer(
                upload.AttributeStaging,
                _benchAttributesBuffer,
                upload.AttributeCopies);
            frame.PendingSparseUploads.Add(upload);
            uploadCount++;
            uploadedPages += upload.PageCount;
        }

        int uploadedMarkers = 0;
        while (_pendingSparseMarkerUploads.Count > 0)
        {
            PendingSparseMarkerUpload marker = _pendingSparseMarkerUploads.Dequeue();
            VkBufferMemoryBarrier hostBarrier = new()
            {
                SrcAccessMask = VkAccessFlags.HostWriteBit,
                DstAccessMask = VkAccessFlags.TransferReadBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = marker.Staging,
                Offset = ByteSize.Zero,
                Size = _benchNanoVdbSize
            };
            _commandBuffer.PipelineBarrier(
                VkPipelineStageFlags.HostBit,
                VkPipelineStageFlags.TransferBit,
                VkDependencyFlags.None,
                [],
                [hostBarrier],
                []);
            VkBufferCopy markerCopy = new()
            {
                SrcOffset = ByteSize.Zero,
                DstOffset = ByteSize.Zero,
                Size = _benchNanoVdbSize
            };
            _commandBuffer.CopyBuffer(marker.Staging, _benchNanoVdbBuffer, [markerCopy]);
            frame.PendingSparseMarkerUploads.Add(marker);
            uploadedMarkers++;
        }

        VkBufferMemoryBarrier* barriers = stackalloc VkBufferMemoryBarrier[3];
        barriers[0] = new VkBufferMemoryBarrier
        {
            SrcAccessMask = VkAccessFlags.TransferWriteBit,
            DstAccessMask = VkAccessFlags.ShaderReadBit,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Buffer = _benchDistanceBuffer,
            Offset = ByteSize.Zero,
            Size = _benchDistanceSize
        };
        barriers[1] = new VkBufferMemoryBarrier
        {
            SrcAccessMask = VkAccessFlags.TransferWriteBit,
            DstAccessMask = VkAccessFlags.ShaderReadBit,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Buffer = _benchAttributesBuffer,
            Offset = ByteSize.Zero,
            Size = _benchAttributesSize
        };
        int shaderBarrierCount = 2;
        if (uploadedMarkers > 0)
        {
            barriers[2] = new VkBufferMemoryBarrier
            {
                SrcAccessMask = VkAccessFlags.TransferWriteBit,
                DstAccessMask = VkAccessFlags.ShaderReadBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = _benchNanoVdbBuffer,
                Offset = ByteSize.Zero,
                Size = _benchNanoVdbSize
            };
            shaderBarrierCount++;
        }
        _commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.TransferBit,
            VkPipelineStageFlags.FragmentShaderBit,
            VkDependencyFlags.None,
            [],
            new ReadOnlySpan<VkBufferMemoryBarrier>(barriers, shaderBarrierCount),
            []);

        TerrainDiagnostics.Bench(
            $"SPARSE_EDIT_UPLOAD_RECORDED batches={uploadCount} pages={uploadedPages} markers={uploadedMarkers}");
    }

    private void ReleaseCompletedSparsePageUploads(FrameContext frame)
    {
        foreach (PendingSparsePageUpload upload in frame.PendingSparseUploads)
        {
            _allocator.DestroyBuffer(upload.DistanceStaging, upload.DistanceAllocation);
            _allocator.DestroyBuffer(upload.AttributeStaging, upload.AttributeAllocation);
        }
        frame.PendingSparseUploads.Clear();

        foreach (PendingSparseMarkerUpload marker in frame.PendingSparseMarkerUploads)
            _allocator.DestroyBuffer(marker.Staging, marker.Allocation);
        frame.PendingSparseMarkerUploads.Clear();
    }

    /// <summary>
    /// Releases optional volume-benchmark resources when the user returns to MainMesh.
    /// This is a one-shot mode transition, not part of the frame loop.
    /// </summary>
    public void ReleaseTerrainVolumeBenchStorage()
    {
        if (!_benchStorageReady &&
            !_benchPageTableCreated &&
            !_benchDistanceCreated &&
            !_benchAttributesCreated &&
            !_benchNanoVdbCreated &&
            !_benchSparsePipelineCreated &&
            !_benchNanoVdbPipelineCreated)
            return;

        long started = Stopwatch.GetTimestamp();
        _device.WaitIdle();
        ReleaseAllSparsePageUploads();
        DestroyTerrainVolumeBenchResources();
        TerrainDiagnostics.Bench(
            $"VOLUME_BACKEND_RELEASED elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}");
    }

    public void InitializeTerrainVolumeBenchStorage(TerrainVolumeBenchSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (_benchStorageReady)
            return;

        long totalStarted = Stopwatch.GetTimestamp();
        TerrainDiagnostics.Bench(
            $"SPARSE_INIT_BEGIN sourceVersion={snapshot.SourceVersion} pages={snapshot.Tiles.Length:N0}");

        try
        {
            int pageTableBytes = checked(snapshot.PageTable.Length * sizeof(uint));
            int distanceBytes = checked(snapshot.SignedDistanceQ8.Length * sizeof(short));
            int attributeBytes = checked(snapshot.MaterialFlags.Length * sizeof(uint));
            // Vulkan exposes this limit as uint32_t. BRUTAL currently maps it to int,
            // so 0xFFFFFFFF appears as -1 and must be reinterpreted, not compared as signed.
            uint maxStorageBufferRange = unchecked(
                (uint)_physicalDevice.GetProperties().Limits.MaxStorageBufferRange);
            SetTerrainBenchBufferSizes(pageTableBytes, distanceBytes, attributeBytes);
            TerrainDiagnostics.Bench(
                $"SPARSE_SSBO_LIMIT maxRange={maxStorageBufferRange:N0} " +
                $"pageTableBytes={pageTableBytes:N0} distanceBytes={distanceBytes:N0} " +
                $"attributeBytes={attributeBytes:N0}");

            if (checked((uint)pageTableBytes) > maxStorageBufferRange ||
                checked((uint)distanceBytes) > maxStorageBufferRange ||
                checked((uint)attributeBytes) > maxStorageBufferRange)
                throw new NotSupportedException(
                    $"Terrain benchmark SSBO exceeds maxStorageBufferRange={maxStorageBufferRange:N0} bytes.");

            _benchPageTableBuffer = UploadStorageBuffer(
                MemoryMarshal.AsBytes(snapshot.PageTable.AsSpan()),
                out _benchPageTableAllocation,
                "page-table");
            _benchPageTableCreated = true;

            _benchDistanceBuffer = UploadStorageBuffer(
                MemoryMarshal.AsBytes(snapshot.SignedDistanceQ8.AsSpan()),
                out _benchDistanceAllocation,
                "signed-distance-q8");
            _benchDistanceCreated = true;

            _benchAttributesBuffer = UploadStorageBuffer(
                MemoryMarshal.AsBytes(snapshot.MaterialFlags.AsSpan()),
                out _benchAttributesAllocation,
                "material-flags");
            _benchAttributesCreated = true;

            uint[] emptyGrid = new uint[TerrainEditMarkerBytes / sizeof(uint)];
            _benchNanoVdbBuffer = UploadStorageBuffer(
                MemoryMarshal.AsBytes(emptyGrid.AsSpan()),
                out _benchNanoVdbAllocation,
                "sparse-edit-markers");
            _benchNanoVdbCreated = true;

            _benchBoundsMin = snapshot.BoundsMin;
            _benchBoundsMax = snapshot.BoundsMax;
            _benchSourceVersion = snapshot.SourceVersion;
            _benchPageCount = snapshot.Tiles.Length;
            _benchGpuBytes = pageTableBytes + distanceBytes + attributeBytes;
            _benchNanoVdbBytes = TerrainEditMarkerBytes;

            long descriptorStarted = Stopwatch.GetTimestamp();
            TerrainDiagnostics.Bench("SPARSE_DESCRIPTOR_CREATE_BEGIN");
            CreateTerrainBenchDescriptors();
            TerrainDiagnostics.Bench(
                $"SPARSE_DESCRIPTOR_CREATE_DONE elapsedMs={Stopwatch.GetElapsedTime(descriptorStarted).TotalMilliseconds:0.###}");

            _benchSparsePipeline = CreateTerrainVolumePipeline(
                BuildTerrainVolumeFragmentShader(nanoVdb: false),
                "terrain-sparse-brick"u8);
            _benchSparsePipelineCreated = true;
            _benchStorageReady = true;

            _benchNanoStatus = _shaderFloat64Supported
                ? "Waiting for raw NanoVDB grid"
                : "Unavailable: Vulkan shaderFloat64 is not supported by the selected GPU";

            double totalMs = Stopwatch.GetElapsedTime(totalStarted).TotalMilliseconds;
            TerrainDiagnostics.Bench(
                $"SPARSE_INIT_READY sourceVersion={_benchSourceVersion} pages={snapshot.Tiles.Length:N0} " +
                $"gpuBytes={_benchGpuBytes:N0} totalMs={totalMs:0.###} " +
                $"bounds={_benchBoundsMin}..{_benchBoundsMax}");
            TerrainDiagnostics.Gpu(
                $"VOLUME_BENCH_STORAGE_READY sourceVersion={_benchSourceVersion} " +
                $"pages={snapshot.Tiles.Length} pageTableBytes={pageTableBytes} " +
                $"distanceBytes={distanceBytes} attributeBytes={attributeBytes} " +
                $"gpuBytes={_benchGpuBytes} region={_benchBoundsMin}..{_benchBoundsMax}");
        }
        catch (Exception exception)
        {
            TerrainDiagnostics.Bench(
                $"SPARSE_INIT_FAILED elapsedMs={Stopwatch.GetElapsedTime(totalStarted).TotalMilliseconds:0.###} " +
                $"error={exception}");
            DestroyTerrainVolumeBenchResources();
            throw;
        }
    }

    public void InitializeTerrainVolumeBenchNanoVdb(string rawGridPath)
    {
        if (!_benchStorageReady)
            throw new InvalidOperationException("Sparse volume benchmark storage is not initialized.");
        if (!_shaderFloat64Supported)
        {
            _benchNanoStatus = "Unavailable: shaderFloat64 is not supported";
            throw new NotSupportedException(_benchNanoStatus);
        }
        if (_benchNanoVdbPipelineCreated)
            return;

        long totalStarted = Stopwatch.GetTimestamp();
        TerrainDiagnostics.Bench($"NANOVDB_GPU_INIT_BEGIN path={rawGridPath}");
        try
        {
            long phaseStarted = Stopwatch.GetTimestamp();
            byte[] bytes = File.ReadAllBytes(rawGridPath);
            double fileReadMs = Stopwatch.GetElapsedTime(phaseStarted).TotalMilliseconds;
            phaseStarted = Stopwatch.GetTimestamp();
            NanoVdbGridInfo info = NanoVdbRawGrid.ValidateFloatLevelSet(bytes);
            double validationMs = Stopwatch.GetElapsedTime(phaseStarted).TotalMilliseconds;
            TerrainDiagnostics.Bench(
                $"NANOVDB_GRID_VALIDATED bytes={bytes.Length:N0} gridBytes={info.GridBytes:N0} " +
                $"fileReadMs={fileReadMs:0.###} validationMs={validationMs:0.###} " +
                $"voxel={info.VoxelSizeX:0.###}m bounds={info.BoundsMin}..{info.BoundsMax}");
            uint maxStorageBufferRange = unchecked(
                (uint)_physicalDevice.GetProperties().Limits.MaxStorageBufferRange);
            if (checked((uint)bytes.Length) > maxStorageBufferRange)
                throw new NotSupportedException(
                    $"NanoVDB grid is {bytes.Length:N0} bytes; " +
                    $"maxStorageBufferRange={maxStorageBufferRange:N0} bytes.");

            TerrainDiagnostics.Bench(
                $"NANOVDB_SSBO_LIMIT maxRange={maxStorageBufferRange:N0} gridBytes={bytes.Length:N0}");
            VkBuffer replacement = UploadStorageBuffer(
                bytes,
                out VmaAllocation replacementAllocation,
                "nanovdb-grid");

            VkBuffer previousBuffer = _benchNanoVdbBuffer;
            VmaAllocation previousAllocation = _benchNanoVdbAllocation;
            bool destroyPrevious = _benchNanoVdbCreated;

            _benchNanoVdbBuffer = replacement;
            _benchNanoVdbAllocation = replacementAllocation;
            _benchNanoVdbCreated = true;
            _benchNanoVdbBytes = bytes.Length;
            _benchNanoVdbSize = ByteSize.Of(bytes.Length);
            UpdateTerrainBenchNanoDescriptor();

            if (destroyPrevious)
                _allocator.DestroyBuffer(previousBuffer, previousAllocation);
            _benchNanoVdbPipeline = CreateTerrainVolumePipeline(
                BuildTerrainVolumeFragmentShader(nanoVdb: true),
                "terrain-nanovdb"u8);
            _benchNanoVdbPipelineCreated = true;
            _benchNanoStatus =
                $"Ready: {info.GridBytes:N0} bytes, voxel={info.VoxelSizeX:0.###}m, " +
                $"active bounds={info.BoundsMin}..{info.BoundsMax}";

            TerrainDiagnostics.Bench(
                $"NANOVDB_GPU_INIT_READY gridBytes={info.GridBytes:N0} gpuBytes={_benchNanoVdbBytes:N0} " +
                $"sourceVersion={_benchSourceVersion} totalMs={Stopwatch.GetElapsedTime(totalStarted).TotalMilliseconds:0.###}");
            TerrainDiagnostics.Gpu(
                $"VOLUME_BENCH_NANOVDB_READY bytes={info.GridBytes} " +
                $"voxel=({info.VoxelSizeX:0.###},{info.VoxelSizeY:0.###},{info.VoxelSizeZ:0.###}) " +
                $"bounds={info.BoundsMin}..{info.BoundsMax} sourceVersion={_benchSourceVersion}");
        }
        catch (Exception exception)
        {
            _benchNanoStatus = $"Failed: {exception.Message}";
            TerrainDiagnostics.Bench(
                $"NANOVDB_GPU_INIT_FAILED elapsedMs={Stopwatch.GetElapsedTime(totalStarted).TotalMilliseconds:0.###} " +
                $"error={exception}");
            TerrainDiagnostics.Gpu($"VOLUME_BENCH_NANOVDB_FAILED error={exception}");
            throw;
        }
    }

    public bool DrawTerrainVolumeBench(
        CommandBuffer commandBuffer,
        TerrainVolumeBenchMode mode,
        float yaw,
        float pitch,
        float cameraDistance,
        float aspectRatio,
        Vector3 cameraTarget,
        float sectionHeightMeters,
        bool showHorizontalSlice,
        bool showSurfaceNormals,
        bool highlightBackfaces,
        Vector4 brushPreview,
        Vector3 terrainColor,
        Vector3 backgroundColor,
        Vector3 sunDirection,
        float sunIntensity)
    {
        VkPipeline pipeline;
        if (mode == TerrainVolumeBenchMode.SparseBrick && TerrainBenchSparseReady)
            pipeline = _benchSparsePipeline;
        else if (mode == TerrainVolumeBenchMode.NanoVdb && TerrainBenchNanoReady)
            pipeline = _benchNanoVdbPipeline;
        else
            return false;

        if (_lastLoggedVolumeBackend != (int)mode)
        {
            _lastLoggedVolumeBackend = (int)mode;
            TerrainDiagnostics.Gpu(
                $"VOLUME_PIPELINE_ACTIVE backend={mode} " +
                $"pipeline={(mode == TerrainVolumeBenchMode.SparseBrick ? "SparseBrick-SSBO" : "NanoVDB")} " +
                "draw=fullscreen-triangle vertices=3 legacyMeshDrawCalls=0 " +
                "rayStep=gradient-scaled normalSource=filtered-central-difference normalFilterRadius=0.75");
        }

        int debugFlags = (showSurfaceNormals ? 1 : 0) | (highlightBackfaces ? 2 : 0);
        if (_lastLoggedVolumeDebugFlags != debugFlags)
        {
            _lastLoggedVolumeDebugFlags = debugFlags;
            TerrainDiagnostics.Gpu(
                $"VOLUME_DEBUG_STATE backend={mode} sdfNormals={showSurfaceNormals} " +
                $"backfaceHighlight={highlightBackfaces} " +
                "normalSource=filtered-central-difference " +
                $"rayStepGradient={(mode == TerrainVolumeBenchMode.SparseBrick ? "analytic-trilinear" : "central-difference")}");
        }

        commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, pipeline);

        Span<VkDescriptorSet> descriptorSets = stackalloc VkDescriptorSet[1];
        descriptorSets[0] = _benchDescriptorSet;
        commandBuffer.BindDescriptorSets(
            VkPipelineBindPoint.Graphics,
            _benchPipelineLayout,
            0,
            descriptorSets,
            []);

        Span<float> pushConstants = stackalloc float[32]
        {
            yaw, pitch, cameraDistance, aspectRatio,
            cameraTarget.X, cameraTarget.Y, cameraTarget.Z, terrainColor.Z,
            _benchBoundsMin.X, _benchBoundsMin.Y, _benchBoundsMin.Z, backgroundColor.X,
            _benchBoundsMax.X, _benchBoundsMax.Y, _benchBoundsMax.Z, backgroundColor.Y,
            _extent.Width, _extent.Height, terrainColor.X, terrainColor.Y,
            sectionHeightMeters, showHorizontalSlice ? 1f : 0f,
            showSurfaceNormals ? (highlightBackfaces ? 2f : 1f) : 0f,
            backgroundColor.Z,
            brushPreview.X, brushPreview.Y, brushPreview.Z, brushPreview.W,
            sunDirection.X, sunDirection.Y, sunDirection.Z, sunIntensity
        };

        commandBuffer.PushConstants(
            _benchPipelineLayout,
            VkShaderStageFlags.FragmentBit,
            0,
            MemoryMarshal.AsBytes(pushConstants));
        commandBuffer.Draw(3, 1, 0, 0);
        return true;
    }

    private VkBuffer UploadStorageBuffer(
        ReadOnlySpan<byte> data,
        out VmaAllocation destinationAllocation,
        string bufferName)
    {
        if (data.IsEmpty)
            throw new ArgumentException("Storage buffer payload cannot be empty.", nameof(data));

        long started = Stopwatch.GetTimestamp();
        TerrainDiagnostics.Bench(
            $"GPU_BUFFER_UPLOAD_BEGIN backend=volume buffer={bufferName} bytes={data.Length:N0}");

        ByteSize size = ByteSize.Of(data.Length);
        VkBuffer stagingBuffer = default;
        VmaAllocation stagingAllocation = default;
        VkBuffer destinationBuffer = default;
        destinationAllocation = default;
        bool stagingCreated = false;
        bool destinationCreated = false;
        VkFence fence = default;
        bool fenceCreated = false;

        try
        {
            VkResult stagingResult = _allocator.CreateBuffer(
                new VkBufferCreateInfo
                {
                    Size = size,
                    Usage = VkBufferUsageFlags.TransferSrcBit,
                    SharingMode = VkSharingMode.Exclusive
                },
                new VmaAllocationCreateInfo
                {
                    Usage = VmaMemoryUsage.Auto,
                    Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit |
                            VmaAllocationCreateFlags.MappedBit
                },
                out stagingBuffer,
                out stagingAllocation,
                out VmaAllocationInfo stagingInfo);
            stagingCreated = stagingResult == VkResult.Success;
            if (stagingResult != VkResult.Success || stagingInfo.PMappedData == null)
                throw new InvalidOperationException(
                    $"Terrain benchmark staging allocation failed: {stagingResult}.");

            data.CopyTo(new Span<byte>((void*)stagingInfo.PMappedData, data.Length));
            _allocator.FlushAllocation(stagingAllocation, ByteSize.Zero, size);

            VkResult destinationResult = _allocator.CreateBuffer(
                new VkBufferCreateInfo
                {
                    Size = size,
                    Usage = VkBufferUsageFlags.TransferDstBit |
                            VkBufferUsageFlags.StorageBufferBit,
                    SharingMode = VkSharingMode.Exclusive
                },
                new VmaAllocationCreateInfo
                {
                    Usage = VmaMemoryUsage.Auto
                },
                out destinationBuffer,
                out destinationAllocation,
                out _);
            destinationCreated = destinationResult == VkResult.Success;
            if (destinationResult != VkResult.Success)
                throw new InvalidOperationException(
                    $"Terrain benchmark device storage allocation failed: {destinationResult}.");

            CommandBuffer[] commandBuffers = new CommandBuffer[1];
            _device.AllocateCommandBuffers(
                new VkCommandBufferAllocateInfo
                {
                    CommandPool = _commandPool,
                    Level = VkCommandBufferLevel.Primary
                },
                commandBuffers);

            CommandBuffer upload = commandBuffers[0];
            upload.Begin(new VkCommandBufferBeginInfo
            {
                Flags = VkCommandBufferUsageFlags.OneTimeSubmitBit
            });

            VkBufferMemoryBarrier hostBarrier = new()
            {
                SrcAccessMask = VkAccessFlags.HostWriteBit,
                DstAccessMask = VkAccessFlags.TransferReadBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = stagingBuffer,
                Offset = ByteSize.Zero,
                Size = size
            };
            upload.PipelineBarrier(
                VkPipelineStageFlags.HostBit,
                VkPipelineStageFlags.TransferBit,
                VkDependencyFlags.None,
                [],
                [hostBarrier],
                []);

            VkBufferCopy copy = new()
            {
                SrcOffset = ByteSize.Zero,
                DstOffset = ByteSize.Zero,
                Size = size
            };
            upload.CopyBuffer(stagingBuffer, destinationBuffer, [copy]);

            VkBufferMemoryBarrier shaderBarrier = new()
            {
                SrcAccessMask = VkAccessFlags.TransferWriteBit,
                DstAccessMask = VkAccessFlags.ShaderReadBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = destinationBuffer,
                Offset = ByteSize.Zero,
                Size = size
            };
            upload.PipelineBarrier(
                VkPipelineStageFlags.TransferBit,
                VkPipelineStageFlags.FragmentShaderBit,
                VkDependencyFlags.None,
                [],
                [shaderBarrier],
                []);
            upload.End();

            fence = _device.CreateFence(VkFenceCreateFlags.None, null);
            fenceCreated = true;
            _graphicsQueue.Submit([], [], [upload], [], fence);
            _device.WaitForFence(fence, -1);
            TerrainDiagnostics.Bench(
                $"GPU_BUFFER_UPLOAD_READY backend=volume buffer={bufferName} bytes={data.Length:N0} " +
                $"elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}");

            return destinationBuffer;
        }
        catch (Exception exception)
        {
            TerrainDiagnostics.Bench(
                $"GPU_BUFFER_UPLOAD_FAILED backend=volume buffer={bufferName} bytes={data.Length:N0} " +
                $"elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###} error={exception}");
            if (destinationCreated)
            {
                _allocator.DestroyBuffer(destinationBuffer, destinationAllocation);
                destinationAllocation = default;
            }
            throw;
        }
        finally
        {
            if (fenceCreated)
                _device.DestroyFence(fence, null);
            if (stagingCreated)
                _allocator.DestroyBuffer(stagingBuffer, stagingAllocation);
        }
    }

    private void CreateTerrainBenchDescriptors()
    {
        VkDescriptorSetLayoutBinding* bindings =
            stackalloc VkDescriptorSetLayoutBinding[4];
        for (int i = 0; i < 4; i++)
        {
            bindings[i] = new VkDescriptorSetLayoutBinding
            {
                Binding = i,
                DescriptorType = VkDescriptorType.StorageBuffer,
                DescriptorCount = 1,
                StageFlags = VkShaderStageFlags.FragmentBit
            };
        }

        _benchDescriptorSetLayout = _device.CreateDescriptorSetLayout(
            new VkDescriptorSetLayoutCreateInfo
            {
                BindingCount = 4,
                Bindings = bindings
            },
            null);
        _benchDescriptorSetLayoutCreated = true;

        VkDescriptorPoolSize poolSize = new()
        {
            Type = VkDescriptorType.StorageBuffer,
            DescriptorCount = 4
        };
        _benchDescriptorPool = _device.CreateDescriptorPool(
            new VkDescriptorPoolCreateInfo
            {
                MaxSets = 1,
                PoolSizeCount = 1,
                PoolSizes = &poolSize
            },
            null);
        _benchDescriptorPoolCreated = true;

        VkDescriptorSetLayout layout = _benchDescriptorSetLayout;
        VkDescriptorSet[] sets = new VkDescriptorSet[1];
        _device.AllocateDescriptorSets(
            new VkDescriptorSetAllocateInfo
            {
                DescriptorPool = _benchDescriptorPool,
                DescriptorSetCount = 1,
                SetLayouts = &layout
            },
            sets);
        _benchDescriptorSet = sets[0];

        UpdateTerrainBenchDescriptors();
        VkPushConstantRange pushRange = new()
        {
            StageFlags = VkShaderStageFlags.FragmentBit,
            Offset = (ByteSize32)0,
            Size = (ByteSize32)(sizeof(float) * 32)
        };
        VkDescriptorSetLayout pipelineSetLayout = _benchDescriptorSetLayout;
        _benchPipelineLayout = _device.CreatePipelineLayout(
            new VkPipelineLayoutCreateInfo
            {
                SetLayoutCount = 1,
                SetLayouts = &pipelineSetLayout,
                PushConstantRangeCount = 1,
                PushConstantRanges = &pushRange
            },
            null);
        _benchPipelineLayoutCreated = true;
    }

    private void UpdateTerrainBenchDescriptors()
    {
        VkDescriptorBufferInfo* infos = stackalloc VkDescriptorBufferInfo[4];
        infos[0] = new VkDescriptorBufferInfo
        {
            Buffer = _benchPageTableBuffer,
            Offset = ByteSize.Zero,
            Range = _benchPageTableSize
        };
        infos[1] = new VkDescriptorBufferInfo
        {
            Buffer = _benchDistanceBuffer,
            Offset = ByteSize.Zero,
            Range = _benchDistanceSize
        };
        infos[2] = new VkDescriptorBufferInfo
        {
            Buffer = _benchAttributesBuffer,
            Offset = ByteSize.Zero,
            Range = _benchAttributesSize
        };
        infos[3] = new VkDescriptorBufferInfo
        {
            Buffer = _benchNanoVdbBuffer,
            Offset = ByteSize.Zero,
            Range = _benchNanoVdbSize
        };

        VkWriteDescriptorSet* writes = stackalloc VkWriteDescriptorSet[4];
        for (int i = 0; i < 4; i++)
        {
            writes[i] = new VkWriteDescriptorSet
            {
                DstSet = _benchDescriptorSet,
                DstBinding = i,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.StorageBuffer,
                BufferInfo = &infos[i]
            };
        }

        _device.UpdateDescriptorSets(
            new ReadOnlySpan<VkWriteDescriptorSet>(writes, 4),
            []);
    }

    private void UpdateTerrainBenchNanoDescriptor()
    {
        VkDescriptorBufferInfo info = new()
        {
            Buffer = _benchNanoVdbBuffer,
            Offset = ByteSize.Zero,
            Range = _benchNanoVdbSize
        };
        VkWriteDescriptorSet write = new()
        {
            DstSet = _benchDescriptorSet,
            DstBinding = 3,
            DescriptorCount = 1,
            DescriptorType = VkDescriptorType.StorageBuffer,
            BufferInfo = &info
        };
        _device.UpdateDescriptorSets([write], []);
    }

    private ByteSize _benchPageTableSize;
    private ByteSize _benchDistanceSize;
    private ByteSize _benchAttributesSize;
    private ByteSize _benchNanoVdbSize;

    private VkPipeline CreateTerrainVolumePipeline(ReadOnlySpan<byte> fragmentSource, ReadOnlySpan<byte> name)
    {
        long started = Stopwatch.GetTimestamp();
        string pipelineName = Encoding.UTF8.GetString(name);
        TerrainDiagnostics.Bench($"PIPELINE_CREATE_BEGIN name={pipelineName} shaderBytes={fragmentSource.Length:N0}");
        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();

        using var vertexSpirv = compiler.Compile(
            """
            #version 450
            void main()
            {
                vec2 p = vec2(
                    float((gl_VertexIndex << 1) & 2),
                    float(gl_VertexIndex & 2));
                gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0);
            }
            """u8,
            ShaderKind.VertexShader,
            "terrain-volume-vertex"u8,
            "main"u8,
            options);
        VkShaderModule vertexModule = ShaderModuleExtensions.FromSpirv(
            _device,
            new ReadOnlySpan<byte>(
                vertexSpirv.GetBytes(),
                checked((int)vertexSpirv.GetLength())),
            null);

        using var fragmentSpirv = compiler.Compile(
            fragmentSource,
            ShaderKind.FragmentShader,
            name,
            "main"u8,
            options);
        VkShaderModule fragmentModule = ShaderModuleExtensions.FromSpirv(
            _device,
            new ReadOnlySpan<byte>(
                fragmentSpirv.GetBytes(),
                checked((int)fragmentSpirv.GetLength())),
            null);

        using var shaderStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(vertexModule),
                Presets.ShaderStage.Fragment(fragmentModule)
            ],
            null);

        VkPipelineVertexInputStateCreateInfo vertexInput = new();
        VkViewport viewport = new()
        {
            Width = _extent.Width,
            Height = _extent.Height,
            MinDepth = 0f,
            MaxDepth = 1f
        };
        VkRect2D scissor = new(_extent);
        VkPipelineViewportStateCreateInfo viewportState = new()
        {
            ViewportCount = 1,
            Viewports = &viewport,
            ScissorCount = 1,
            Scissors = &scissor
        };
        VkPipelineDepthStencilStateCreateInfo depthState = new()
        {
            DepthTestEnable = false,
            DepthWriteEnable = false,
            DepthBoundsTestEnable = false,
            StencilTestEnable = false
        };
        VkPipelineColorBlendAttachmentState blendAttachment = new()
        {
            BlendEnable = false,
            ColorWriteMask =
                VkColorComponentFlags.RBit |
                VkColorComponentFlags.GBit |
                VkColorComponentFlags.BBit |
                VkColorComponentFlags.ABit
        };
        VkPipelineColorBlendStateCreateInfo blendState = new()
        {
            AttachmentCount = 1,
            Attachments = &blendAttachment
        };
        using var rasterization = new PtrOwner<VkPipelineRasterizationStateCreateInfo>(
            new VkPipelineRasterizationStateCreateInfo
            {
                CullMode = VkCullModeFlags.None,
                LineWidth = 1f,
                FrontFace = VkFrontFace.Clockwise
            });

        VkPipeline pipeline = _device.CreateGraphicsPipeline(
            VkPipelineCache.NullHandle,
            new VkGraphicsPipelineCreateInfo
            {
                StageCount = shaderStages.Count,
                Stages = shaderStages,
                VertexInputState = &vertexInput,
                InputAssemblyState = Presets.InputAssembly.TriangleList,
                ViewportState = &viewportState,
                RasterizationState = rasterization,
                MultisampleState = Presets.Multisample.None,
                DepthStencilState = &depthState,
                ColorBlendState = &blendState,
                Layout = _benchPipelineLayout,
                RenderPass = _renderPass,
                Subpass = 0
            },
            null);
        TerrainDiagnostics.Bench(
            $"PIPELINE_CREATE_READY name={pipelineName} elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}");
        return pipeline;
    }

    internal static byte[] BuildTerrainVolumeFragmentShader(bool nanoVdb)
    {
        byte[] nanoPrelude = nanoVdb
            ? Encoding.UTF8.GetBytes(
                "#extension GL_ARB_gpu_shader_fp64 : require\n" +
                "#define PNANOVDB_GLSL\n" +
                "#define PNANOVDB_ADDRESS_32\n" +
                "#define TERRAIN_USE_NANOVDB\n")
            : [];
        byte[] dimensionDefinitions = Encoding.UTF8.GetBytes(
            $"#define BENCH_PAGE_COUNT_X {TerrainVolumeBenchSnapshot.PageCountX}\n" +
            $"#define BENCH_PAGE_COUNT_Y {TerrainVolumeBenchSnapshot.PageCountY}\n" +
            $"#define BENCH_PAGE_COUNT_Z {TerrainVolumeBenchSnapshot.PageCountZ}\n" +
            $"#define BENCH_SAMPLE_COUNT_X {TerrainVolumeBenchSnapshot.RegionWidthMeters}\n" +
            $"#define BENCH_SAMPLE_COUNT_Y {TerrainVolumeBenchSnapshot.PageCountY * TerrainVolumeBenchSnapshot.BrickSize}\n" +
            $"#define BENCH_SAMPLE_COUNT_Z {TerrainVolumeBenchSnapshot.RegionDepthMeters}\n");
        byte[] pageTableDeclaration = Encoding.UTF8.GetBytes(
            "layout(set=0,binding=0,std430) readonly buffer BenchPageTable { uint benchPageTable[]; };\n");
        byte[] attributeDeclaration = Encoding.UTF8.GetBytes(
            "layout(set=0,binding=2,std430) readonly buffer BenchAttributeBuffer { uint benchAttributes[]; };\n");
        byte[] backendDeclaration = Encoding.UTF8.GetBytes(nanoVdb
            ? "layout(set=0,binding=3,std430) readonly buffer NanoVdbGridBuffer { uint pnanovdb_buf_data[]; };\n"
            : "layout(set=0,binding=3,std430) readonly buffer TerrainEditMarkerBuffer { vec4 terrainEditMarkers[]; };\n");

        byte[] pushDeclaration = Encoding.UTF8.GetBytes(
            "layout(push_constant) uniform BenchPush { vec4 camera; vec4 target; vec4 boundsMin; vec4 boundsMax; vec4 viewport; vec4 section; vec4 brush; vec4 sun; } pc;\n" +
            "layout(location=0) out vec4 outColor;\n");

        byte[] header = nanoVdb
            ? ReadEmbeddedResource("RimClone.Engine.ThirdParty.NanoVDB.PNanoVDB.h")
            : [];
        byte[] backend = ReadEmbeddedResource(nanoVdb
            ? "RimClone.Engine.Terrain.Shaders.TerrainVolumeNanoVdb.frag"
            : "RimClone.Engine.Terrain.Shaders.TerrainVolumeSparseBrick.frag");
        byte[] common = ReadEmbeddedResource("RimClone.Engine.Terrain.Shaders.TerrainVolumeRaymarch.frag");

        const string version = "#version 450\n";
        byte[] versionBytes = Encoding.UTF8.GetBytes(version);
        int length = checked(
            versionBytes.Length +
            nanoPrelude.Length +
            dimensionDefinitions.Length +
            pageTableDeclaration.Length +
            attributeDeclaration.Length +
            backendDeclaration.Length +
            pushDeclaration.Length +
            header.Length +
            backend.Length +
            common.Length);
        byte[] result = new byte[length];
        int offset = 0;

        Append(versionBytes);
        Append(nanoPrelude);
        Append(dimensionDefinitions);
        Append(pageTableDeclaration);
        Append(attributeDeclaration);
        Append(backendDeclaration);
        Append(pushDeclaration);
        Append(header);
        Append(backend);
        Append(common);
        return result;

        void Append(byte[] bytes)
        {
            bytes.CopyTo(result, offset);
            offset += bytes.Length;
        }
    }

    private static byte[] ReadEmbeddedResource(string name)
    {
        using Stream stream = typeof(VulkanTerrainRenderer).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded resource '{name}' was not found.");
        byte[] bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private void ReleaseAllSparsePageUploads()
    {
        foreach (FrameContext frame in _frames)
            ReleaseCompletedSparsePageUploads(frame);

        while (_pendingSparsePageUploads.Count > 0)
        {
            PendingSparsePageUpload upload = _pendingSparsePageUploads.Dequeue();
            _allocator.DestroyBuffer(upload.DistanceStaging, upload.DistanceAllocation);
            _allocator.DestroyBuffer(upload.AttributeStaging, upload.AttributeAllocation);
        }

        while (_pendingSparseMarkerUploads.Count > 0)
        {
            PendingSparseMarkerUpload marker = _pendingSparseMarkerUploads.Dequeue();
            _allocator.DestroyBuffer(marker.Staging, marker.Allocation);
        }
    }

    private void DestroyTerrainVolumeBenchResources()
    {
        if (_benchNanoVdbPipelineCreated)
        {
            _device.DestroyPipeline(_benchNanoVdbPipeline, null);
            _benchNanoVdbPipelineCreated = false;
        }
        if (_benchSparsePipelineCreated)
        {
            _device.DestroyPipeline(_benchSparsePipeline, null);
            _benchSparsePipelineCreated = false;
        }
        if (_benchPipelineLayoutCreated)
        {
            _device.DestroyPipelineLayout(_benchPipelineLayout, null);
            _benchPipelineLayoutCreated = false;
        }
        if (_benchDescriptorPoolCreated)
        {
            _device.DestroyDescriptorPool(_benchDescriptorPool, null);
            _benchDescriptorPoolCreated = false;
        }
        if (_benchDescriptorSetLayoutCreated)
        {
            _device.DestroyDescriptorSetLayout(_benchDescriptorSetLayout, null);
            _benchDescriptorSetLayoutCreated = false;
        }

        if (_benchNanoVdbCreated)
        {
            _allocator.DestroyBuffer(_benchNanoVdbBuffer, _benchNanoVdbAllocation);
            _benchNanoVdbCreated = false;
        }
        if (_benchAttributesCreated)
        {
            _allocator.DestroyBuffer(_benchAttributesBuffer, _benchAttributesAllocation);
            _benchAttributesCreated = false;
        }
        if (_benchDistanceCreated)
        {
            _allocator.DestroyBuffer(_benchDistanceBuffer, _benchDistanceAllocation);
            _benchDistanceCreated = false;
        }
        if (_benchPageTableCreated)
        {
            _allocator.DestroyBuffer(_benchPageTableBuffer, _benchPageTableAllocation);
            _benchPageTableCreated = false;
        }

        _benchPageTableBuffer = default;
        _benchDistanceBuffer = default;
        _benchAttributesBuffer = default;
        _benchNanoVdbBuffer = default;
        _benchDescriptorSet = default;
        _benchSourceVersion = -1;
        _benchPageCount = 0;
        _benchGpuBytes = 0;
        _benchNanoVdbBytes = 0;
        _benchStorageReady = false;
    }

    private void SetTerrainBenchBufferSizes(int pageTableBytes, int distanceBytes, int attributeBytes)
    {
        _benchPageTableSize = ByteSize.Of(pageTableBytes);
        _benchDistanceSize = ByteSize.Of(distanceBytes);
        _benchAttributesSize = ByteSize.Of(attributeBytes);
        _benchNanoVdbSize = ByteSize.Of(TerrainEditMarkerBytes);
    }
}
