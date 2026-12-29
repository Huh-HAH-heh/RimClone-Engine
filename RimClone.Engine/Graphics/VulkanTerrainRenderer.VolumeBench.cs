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

    private VkBuffer _benchMarkerBuffer;
    private VmaAllocation _benchMarkerAllocation;
    private bool _benchMarkerCreated;

    private VkDescriptorSetLayout _benchDescriptorSetLayout;
    private VkDescriptorPool _benchDescriptorPool;
    private VkDescriptorSet _benchDescriptorSet;
    private VkPipelineLayout _benchPipelineLayout;
    private VkPipeline _benchSparsePipeline;

    private bool _benchDescriptorSetLayoutCreated;
    private bool _benchDescriptorPoolCreated;
    private bool _benchPipelineLayoutCreated;
    private bool _benchSparsePipelineCreated;
    private bool _benchStorageReady;

    private Vector3 _benchBoundsMin;
    private Vector3 _benchBoundsMax;
    private long _benchSourceVersion = -1;
    private long _benchGpuBytes;
    private int _benchPageCount;
    private int _benchPageCapacity;
    private long _benchMarkerBytes;
    private const int SparsePageReserveMinimum = TerrainVolumeBenchSnapshot.InitialPageReserveCount;

    private const int TerrainEditMarkerCapacity = 12;
    private const int TerrainEditMarkerHeaderVectors = 1;
    private const int TerrainEditMarkerVectorsPerMarker = 3;
    private const int TerrainAiVisionSettingsVectorIndex =
        TerrainEditMarkerHeaderVectors +
        TerrainEditMarkerCapacity * TerrainEditMarkerVectorsPerMarker;
    private const int TerrainAiVisionTimeVectorIndex =
        TerrainAiVisionSettingsVectorIndex + 1;
    private const int TerrainEditMarkerFloatCount =
        (TerrainAiVisionTimeVectorIndex + 1) * 4;
    private const int TerrainEditMarkerBytes =
        TerrainEditMarkerFloatCount * sizeof(float);
    private const int TerrainAiVisionSettingsBytes = 8 * sizeof(float);
    private const int TerrainAiVisionSettingsOffsetBytes =
        TerrainAiVisionSettingsVectorIndex * 4 * sizeof(float);
    private const int TerrainAiVisionEnableBytes = sizeof(float);
    private const int TerrainAiVisionEnableOffsetBytes = sizeof(float);

    private Vector4 _aiVisionSettings;
    private float _aiVisionTimeSeconds;

    private readonly Queue<PendingSparsePageUpload> _pendingSparsePageUploads = new();
    private readonly Queue<PendingSparseMarkerUpload> _pendingSparseMarkerUploads = new();
    private int _lastLoggedVolumeBackend = int.MinValue;
    private int _lastLoggedVolumeUnavailableMode = int.MinValue;
    private int _lastLoggedVolumeDebugFlags = -1;

    private readonly record struct PendingSparseMarkerUpload(
        VkBuffer Staging,
        VmaAllocation Allocation,
        ByteSize Size,
        ByteSize DestinationOffset);

    private readonly record struct PendingSparsePageUpload(
        VkBuffer DistanceStaging,
        VmaAllocation DistanceAllocation,
        VkBuffer AttributeStaging,
        VmaAllocation AttributeAllocation,
        VkBuffer PageTableStaging,
        VmaAllocation PageTableAllocation,
        VkBufferCopy[] DistanceCopies,
        VkBufferCopy[] AttributeCopies,
        VkBufferCopy[] PageTableCopies,
        int PageCount,
        int PageTableUpdateCount,
        long SourceVersion);

    public bool TerrainBenchSparseReady => _benchStorageReady && _benchSparsePipelineCreated;
    public long TerrainBenchGpuBytes => _benchGpuBytes + _benchMarkerBytes + _terrainPbrGpuBytes;
    public long TerrainBenchSourceVersion => _benchSourceVersion;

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
        if (batch.PageTiles.Length != batch.PageCount ||
            batch.SignedDistanceQ8.Length != expectedSamples ||
            batch.MaterialFlags.Length != expectedSamples ||
            batch.TotalAllocatedPageCount < _benchPageCount)
            throw new ArgumentException("Sparse page patch payload has an invalid shape.", nameof(batch));

        bool resizedBuffers = EnsureSparsePageCapacity(batch.TotalAllocatedPageCount);
        const int samplesPerPage = TerrainVolumeBenchSnapshot.ValuesPerBrick;
        int distanceBytesPerPage = checked(samplesPerPage * sizeof(short));
        int attributeBytesPerPage = checked(samplesPerPage * sizeof(uint));

        VkBuffer distanceStaging = default;
        VmaAllocation distanceAllocation = default;
        VkBuffer attributeStaging = default;
        VmaAllocation attributeAllocation = default;
        VkBuffer pageTableStaging = default;
        VmaAllocation pageTableAllocation = default;
        bool distanceStagingCreated = false;
        bool attributeStagingCreated = false;
        bool pageTableStagingCreated = false;

        try
        {
            distanceStaging = CreateSparseUpdateStagingBuffer(
                MemoryMarshal.AsBytes(batch.SignedDistanceQ8.AsSpan()),
                out distanceAllocation);
            distanceStagingCreated = true;
            attributeStaging = CreateSparseUpdateStagingBuffer(
                MemoryMarshal.AsBytes(batch.MaterialFlags.AsSpan()),
                out attributeAllocation);
            attributeStagingCreated = true;

            var distanceCopies = new VkBufferCopy[batch.PageCount];
            var attributeCopies = new VkBufferCopy[batch.PageCount];
            for (int i = 0; i < batch.PageCount; i++)
            {
                int page = batch.PageIndices[i];
                if ((uint)page >= (uint)batch.TotalAllocatedPageCount ||
                    page >= _benchPageCapacity)
                    throw new ArgumentOutOfRangeException(nameof(batch),
                        "Sparse page index exceeds the allocated SSBO page capacity.");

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

            VkBufferCopy[] pageTableCopies = [];
            if (batch.NewPageCount > 0)
            {
                uint[] pageTableValues = new uint[batch.NewPageCount];
                pageTableCopies = new VkBufferCopy[batch.NewPageCount];
                for (int i = 0; i < batch.NewPageCount; i++)
                {
                    TerrainVolumePageAllocation allocation = batch.NewPages[i];
                    if ((uint)allocation.PageTableIndex >= TerrainVolumeBenchSnapshot.PageTableLength ||
                        allocation.PageIndex < _benchPageCount ||
                        allocation.PageIndex >= batch.TotalAllocatedPageCount)
                        throw new ArgumentOutOfRangeException(nameof(batch),
                            "New SparseBrick page-table mapping is invalid.");

                    pageTableValues[i] = checked((uint)allocation.PageIndex);
                    pageTableCopies[i] = new VkBufferCopy
                    {
                        SrcOffset = ByteSize.Of(checked(i * sizeof(uint))),
                        DstOffset = ByteSize.Of(checked(allocation.PageTableIndex * sizeof(uint))),
                        Size = ByteSize.Of(sizeof(uint))
                    };
                }

                pageTableStaging = CreateSparseUpdateStagingBuffer(
                    MemoryMarshal.AsBytes(pageTableValues.AsSpan()),
                    out pageTableAllocation);
                pageTableStagingCreated = true;
            }

            _pendingSparsePageUploads.Enqueue(new PendingSparsePageUpload(
                distanceStaging,
                distanceAllocation,
                attributeStaging,
                attributeAllocation,
                pageTableStaging,
                pageTableAllocation,
                distanceCopies,
                attributeCopies,
                pageTableCopies,
                batch.PageCount,
                batch.NewPageCount,
                batch.SourceVersion));

            _benchPageCount = batch.TotalAllocatedPageCount;
            _benchSourceVersion = batch.SourceVersion;
            if (batch.NewPageCount > 0)
            {
                TerrainDiagnostics.SparsePagesAllocated(
                    batch.NewPageCount,
                    _benchPageCount,
                    _benchPageCapacity,
                    resizedBuffers);
            }

            TerrainDiagnostics.Bench(
                $"SPARSE_EDIT_UPLOAD_QUEUED version={batch.SourceVersion} pages={batch.PageCount} " +
                $"newPages={batch.NewPageCount} pageTableEntries={batch.NewPageCount} capacity={_benchPageCapacity} " +
                $"distanceBytes={batch.SignedDistanceQ8.Length * sizeof(short):N0} " +
                $"attributeBytes={batch.MaterialFlags.Length * sizeof(uint):N0}");
        }
        catch
        {
            if (distanceStagingCreated)
                _allocator.DestroyBuffer(distanceStaging, distanceAllocation);
            if (attributeStagingCreated)
                _allocator.DestroyBuffer(attributeStaging, attributeAllocation);
            if (pageTableStagingCreated)
                _allocator.DestroyBuffer(pageTableStaging, pageTableAllocation);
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

        Span<float> packed = stackalloc float[TerrainEditMarkerFloatCount];
        packed.Clear();
        packed[0] = markers.Length;
        packed[1] = _aiVisionSettings.X;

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
        int aiSettingsOffset = TerrainAiVisionSettingsVectorIndex * 4;
        packed[aiSettingsOffset] = _aiVisionSettings.X;
        packed[aiSettingsOffset + 1] = _aiVisionSettings.Y;
        packed[aiSettingsOffset + 2] = _aiVisionSettings.Z;
        packed[aiSettingsOffset + 3] = _aiVisionSettings.W;
        packed[TerrainAiVisionTimeVectorIndex * 4] = _aiVisionTimeSeconds;


        VkBuffer staging = CreateSparseUpdateStagingBuffer(
            MemoryMarshal.AsBytes(packed),
            out VmaAllocation allocation);
        _pendingSparseMarkerUploads.Enqueue(new PendingSparseMarkerUpload(
            staging, allocation, _benchMarkerSize, ByteSize.Zero));
        TerrainDiagnostics.Bench(
            $"SPARSE_MARKERS_QUEUED count={markers.Length} bytes={TerrainEditMarkerBytes}");
    }
    public void QueueTerrainAiVisionSettings(
        bool enabled,
        float noiseIntensity,
        float gridBrightness,
        float contourStrength,
        float timeSeconds)
    {
        if (!_benchStorageReady)
            return;

        bool wasEnabled = _aiVisionSettings.X > 0.5f;
        Vector4 nextSettings = enabled
            ? new Vector4(
                1f,
                Math.Clamp(noiseIntensity, 0f, 1f),
                Math.Clamp(gridBrightness, 0f, 1f),
                Math.Clamp(contourStrength, 0f, 1f))
            : new Vector4(0f, _aiVisionSettings.Y, _aiVisionSettings.Z, _aiVisionSettings.W);

        float nextTime = _aiVisionTimeSeconds;
        if (enabled && float.IsFinite(timeSeconds))
            nextTime = MathF.Floor(Math.Max(0f, timeSeconds) * 15f) / 15f;

        if (nextSettings == _aiVisionSettings &&
            (!enabled || nextTime == _aiVisionTimeSeconds))
            return;

        _aiVisionSettings = nextSettings;
        if (enabled)
            _aiVisionTimeSeconds = nextTime;

        if (enabled != wasEnabled)
        {
            Span<float> enabledValue = stackalloc float[1] { enabled ? 1f : 0f };
            VkBuffer enableStaging = CreateSparseUpdateStagingBuffer(
                MemoryMarshal.AsBytes(enabledValue),
                out VmaAllocation enableAllocation);
            _pendingSparseMarkerUploads.Enqueue(new PendingSparseMarkerUpload(
                enableStaging,
                enableAllocation,
                ByteSize.Of(TerrainAiVisionEnableBytes),
                ByteSize.Of(TerrainAiVisionEnableOffsetBytes)));
        }

        Span<float> packed = stackalloc float[8]
        {
            _aiVisionSettings.X,
            _aiVisionSettings.Y,
            _aiVisionSettings.Z,
            _aiVisionSettings.W,
            _aiVisionTimeSeconds,
            0f,
            0f,
            0f
        };

        VkBuffer staging = CreateSparseUpdateStagingBuffer(
            MemoryMarshal.AsBytes(packed),
            out VmaAllocation allocation);
        _pendingSparseMarkerUploads.Enqueue(new PendingSparseMarkerUpload(
            staging,
            allocation,
            ByteSize.Of(TerrainAiVisionSettingsBytes),
            ByteSize.Of(TerrainAiVisionSettingsOffsetBytes)));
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
        int uploadedPageTableEntries = 0;
        bool uploadMarkers = _pendingSparseMarkerUploads.Count > 0;
        bool uploadPageTable = false;
        foreach (PendingSparsePageUpload queued in _pendingSparsePageUploads)
            uploadPageTable |= queued.PageTableUpdateCount > 0;

        VkBufferMemoryBarrier* destinationReadBarriers = stackalloc VkBufferMemoryBarrier[4];
        int destinationBarrierCount = 0;
        destinationReadBarriers[destinationBarrierCount++] = new VkBufferMemoryBarrier
        {
            SrcAccessMask = VkAccessFlags.ShaderReadBit,
            DstAccessMask = VkAccessFlags.TransferWriteBit,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Buffer = _benchDistanceBuffer,
            Offset = ByteSize.Zero,
            Size = _benchDistanceSize
        };
        destinationReadBarriers[destinationBarrierCount++] = new VkBufferMemoryBarrier
        {
            SrcAccessMask = VkAccessFlags.ShaderReadBit,
            DstAccessMask = VkAccessFlags.TransferWriteBit,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Buffer = _benchAttributesBuffer,
            Offset = ByteSize.Zero,
            Size = _benchAttributesSize
        };
        if (uploadPageTable)
        {
            destinationReadBarriers[destinationBarrierCount++] = new VkBufferMemoryBarrier
            {
                SrcAccessMask = VkAccessFlags.ShaderReadBit,
                DstAccessMask = VkAccessFlags.TransferWriteBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = _benchPageTableBuffer,
                Offset = ByteSize.Zero,
                Size = _benchPageTableSize
            };
        }
        if (uploadMarkers)
        {
            destinationReadBarriers[destinationBarrierCount++] = new VkBufferMemoryBarrier
            {
                SrcAccessMask = VkAccessFlags.ShaderReadBit,
                DstAccessMask = VkAccessFlags.TransferWriteBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = _benchMarkerBuffer,
                Offset = ByteSize.Zero,
                Size = _benchMarkerSize
            };
        }

        _commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.FragmentShaderBit,
            VkPipelineStageFlags.TransferBit,
            VkDependencyFlags.None,
            [],
            new ReadOnlySpan<VkBufferMemoryBarrier>(destinationReadBarriers, destinationBarrierCount),
            []);

        VkBufferMemoryBarrier* hostBarriers = stackalloc VkBufferMemoryBarrier[3];
        while (_pendingSparsePageUploads.Count > 0)
        {
            PendingSparsePageUpload upload = _pendingSparsePageUploads.Dequeue();
            int hostBarrierCount = 2;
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
            if (upload.PageTableUpdateCount > 0)
            {
                hostBarriers[hostBarrierCount++] = new VkBufferMemoryBarrier
                {
                    SrcAccessMask = VkAccessFlags.HostWriteBit,
                    DstAccessMask = VkAccessFlags.TransferReadBit,
                    SrcQueueFamilyIndex = -1,
                    DstQueueFamilyIndex = -1,
                    Buffer = upload.PageTableStaging,
                    Offset = ByteSize.Zero,
                    Size = ByteSize.Of(upload.PageTableUpdateCount * sizeof(uint))
                };
            }

            _commandBuffer.PipelineBarrier(
                VkPipelineStageFlags.HostBit,
                VkPipelineStageFlags.TransferBit,
                VkDependencyFlags.None,
                [],
                new ReadOnlySpan<VkBufferMemoryBarrier>(hostBarriers, hostBarrierCount),
                []);

            _commandBuffer.CopyBuffer(upload.DistanceStaging, _benchDistanceBuffer, upload.DistanceCopies);
            _commandBuffer.CopyBuffer(upload.AttributeStaging, _benchAttributesBuffer, upload.AttributeCopies);
            if (upload.PageTableUpdateCount > 0)
            {
                _commandBuffer.CopyBuffer(upload.PageTableStaging, _benchPageTableBuffer, upload.PageTableCopies);
                uploadedPageTableEntries += upload.PageTableUpdateCount;
            }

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
                Size = marker.Size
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
                DstOffset = marker.DestinationOffset,
                Size = marker.Size
            };
            _commandBuffer.CopyBuffer(marker.Staging, _benchMarkerBuffer, [markerCopy]);
            frame.PendingSparseMarkerUploads.Add(marker);
            uploadedMarkers++;
        }

        VkBufferMemoryBarrier* barriers = stackalloc VkBufferMemoryBarrier[4];
        int shaderBarrierCount = 0;
        barriers[shaderBarrierCount++] = new VkBufferMemoryBarrier
        {
            SrcAccessMask = VkAccessFlags.TransferWriteBit,
            DstAccessMask = VkAccessFlags.ShaderReadBit,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Buffer = _benchDistanceBuffer,
            Offset = ByteSize.Zero,
            Size = _benchDistanceSize
        };
        barriers[shaderBarrierCount++] = new VkBufferMemoryBarrier
        {
            SrcAccessMask = VkAccessFlags.TransferWriteBit,
            DstAccessMask = VkAccessFlags.ShaderReadBit,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Buffer = _benchAttributesBuffer,
            Offset = ByteSize.Zero,
            Size = _benchAttributesSize
        };
        if (uploadedPageTableEntries > 0)
        {
            barriers[shaderBarrierCount++] = new VkBufferMemoryBarrier
            {
                SrcAccessMask = VkAccessFlags.TransferWriteBit,
                DstAccessMask = VkAccessFlags.ShaderReadBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = _benchPageTableBuffer,
                Offset = ByteSize.Zero,
                Size = _benchPageTableSize
            };
        }
        if (uploadedMarkers > 0)
        {
            barriers[shaderBarrierCount++] = new VkBufferMemoryBarrier
            {
                SrcAccessMask = VkAccessFlags.TransferWriteBit,
                DstAccessMask = VkAccessFlags.ShaderReadBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = _benchMarkerBuffer,
                Offset = ByteSize.Zero,
                Size = _benchMarkerSize
            };
        }
        _commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.TransferBit,
            VkPipelineStageFlags.FragmentShaderBit,
            VkDependencyFlags.None,
            [],
            new ReadOnlySpan<VkBufferMemoryBarrier>(barriers, shaderBarrierCount),
            []);

        TerrainDiagnostics.Bench(
            $"SPARSE_EDIT_UPLOAD_RECORDED batches={uploadCount} pages={uploadedPages} " +
            $"pageTableEntries={uploadedPageTableEntries} markers={uploadedMarkers}");
    }

    private void ReleaseCompletedSparsePageUploads(FrameContext frame)
    {
        foreach (PendingSparsePageUpload upload in frame.PendingSparseUploads)
        {
            _allocator.DestroyBuffer(upload.DistanceStaging, upload.DistanceAllocation);
            _allocator.DestroyBuffer(upload.AttributeStaging, upload.AttributeAllocation);
            if (upload.PageTableUpdateCount > 0)
                _allocator.DestroyBuffer(upload.PageTableStaging, upload.PageTableAllocation);
        }
        frame.PendingSparseUploads.Clear();

        foreach (PendingSparseMarkerUpload marker in frame.PendingSparseMarkerUploads)
            _allocator.DestroyBuffer(marker.Staging, marker.Allocation);
        frame.PendingSparseMarkerUploads.Clear();
    }

    /// <summary>
    /// Releases SparseBrick GPU resources after the device has reached an idle point.
    /// This is a one-shot mode transition, not part of the frame loop.
    /// </summary>
    public void ReleaseTerrainVolumeBenchStorage()
    {
        if (!_benchStorageReady &&
            !_benchPageTableCreated &&
            !_benchDistanceCreated &&
            !_benchAttributesCreated &&
            !_benchMarkerCreated &&
            !_benchSparsePipelineCreated &&
            !_terrainPbrAlbedoCreated &&
            !_terrainPbrNormalCreated &&
            !_terrainPbrSurfaceCreated &&
            !_terrainPbrSamplerCreated)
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
            int logicalDistanceBytes = checked(snapshot.SignedDistanceQ8.Length * sizeof(short));
            int logicalAttributeBytes = checked(snapshot.MaterialFlags.Length * sizeof(uint));
            uint maxStorageBufferRange = unchecked(
                (uint)_physicalDevice.GetProperties().Limits.MaxStorageBufferRange);
            int pageCapacity = CalculateInitialSparsePageCapacity(
                snapshot.Tiles.Length, maxStorageBufferRange);
            int distanceCapacityBytes = checked(
                pageCapacity * TerrainVolumeBenchSnapshot.ValuesPerBrick * sizeof(short));
            int attributeCapacityBytes = checked(
                pageCapacity * TerrainVolumeBenchSnapshot.ValuesPerBrick * sizeof(uint));

            SetTerrainBenchBufferSizes(pageTableBytes, distanceCapacityBytes, attributeCapacityBytes);
            TerrainDiagnostics.Bench(
                $"SPARSE_SSBO_LIMIT maxRange={maxStorageBufferRange:N0} " +
                $"pageTableBytes={pageTableBytes:N0} logicalDistanceBytes={logicalDistanceBytes:N0} " +
                $"logicalAttributeBytes={logicalAttributeBytes:N0} " +
                $"distanceCapacityBytes={distanceCapacityBytes:N0} " +
                $"attributeCapacityBytes={attributeCapacityBytes:N0}");

            if (checked((uint)pageTableBytes) > maxStorageBufferRange ||
                checked((uint)distanceCapacityBytes) > maxStorageBufferRange ||
                checked((uint)attributeCapacityBytes) > maxStorageBufferRange)
                throw new NotSupportedException(
                    $"Terrain SparseBrick SSBO exceeds maxStorageBufferRange={maxStorageBufferRange:N0} bytes.");

            _benchPageTableBuffer = UploadStorageBuffer(
                MemoryMarshal.AsBytes(snapshot.PageTable.AsSpan()),
                out _benchPageTableAllocation,
                "page-table");
            _benchPageTableCreated = true;

            _benchDistanceBuffer = UploadStorageBuffer(
                MemoryMarshal.AsBytes(snapshot.SignedDistanceQ8.AsSpan()),
                out _benchDistanceAllocation,
                "signed-distance-q8",
                distanceCapacityBytes);
            _benchDistanceCreated = true;

            _benchAttributesBuffer = UploadStorageBuffer(
                MemoryMarshal.AsBytes(snapshot.MaterialFlags.AsSpan()),
                out _benchAttributesAllocation,
                "material-flags",
                attributeCapacityBytes);
            _benchAttributesCreated = true;

            uint[] emptyGrid = new uint[TerrainEditMarkerBytes / sizeof(uint)];
            _benchMarkerBuffer = UploadStorageBuffer(
                MemoryMarshal.AsBytes(emptyGrid.AsSpan()),
                out _benchMarkerAllocation,
                "sparse-edit-markers");
            _benchMarkerCreated = true;

            InitializeTerrainPbrTextures();

            _benchBoundsMin = snapshot.BoundsMin;
            _benchBoundsMax = snapshot.BoundsMax;
            _benchSourceVersion = snapshot.SourceVersion;
            _benchPageCount = snapshot.AllocatedPageCount;
            _benchPageCapacity = pageCapacity;
            _benchGpuBytes = pageTableBytes + distanceCapacityBytes + attributeCapacityBytes;
            _benchMarkerBytes = TerrainEditMarkerBytes;

            long descriptorStarted = Stopwatch.GetTimestamp();
            TerrainDiagnostics.Bench("SPARSE_DESCRIPTOR_CREATE_BEGIN");
            CreateTerrainBenchDescriptors();
            TerrainDiagnostics.Bench(
                $"SPARSE_DESCRIPTOR_CREATE_DONE elapsedMs={Stopwatch.GetElapsedTime(descriptorStarted).TotalMilliseconds:0.###}");

            _benchSparsePipeline = CreateTerrainVolumePipeline(
                BuildTerrainVolumeFragmentShader(),
                "terrain-sparse-brick"u8);
            _benchSparsePipelineCreated = true;
            _benchStorageReady = true;

            double totalMs = Stopwatch.GetElapsedTime(totalStarted).TotalMilliseconds;
            TerrainDiagnostics.Bench(
                $"SPARSE_PAGE_CAPACITY allocated={_benchPageCount} capacity={_benchPageCapacity} " +
                $"reserve={_benchPageCapacity - _benchPageCount} resizedBuffers=false");
            TerrainDiagnostics.Bench(
                $"SPARSE_INIT_READY sourceVersion={_benchSourceVersion} pages={snapshot.Tiles.Length:N0} " +
                $"gpuBytes={TerrainBenchGpuBytes:N0} pbrGpuBytes={_terrainPbrGpuBytes:N0} " +
                $"totalMs={totalMs:0.###} bounds={_benchBoundsMin}..{_benchBoundsMax}");
            TerrainDiagnostics.Gpu(
                $"VOLUME_BENCH_STORAGE_READY sourceVersion={_benchSourceVersion} " +
                $"pages={snapshot.Tiles.Length} pageTableBytes={pageTableBytes} " +
                $"distanceBytes={distanceCapacityBytes} attributeBytes={attributeCapacityBytes} " +
                $"pageCapacity={pageCapacity} pbrBytes={_terrainPbrGpuBytes} gpuBytes={TerrainBenchGpuBytes} " +
                $"region={_benchBoundsMin}..{_benchBoundsMax}");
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

    public bool DrawTerrainVolumeBench(
        CommandBuffer commandBuffer,
        TerrainVolumeBenchMode mode,
        float yaw,
        float pitch,
        float cameraDistance,
        float cameraFovDegrees,
        Vector3 cameraTarget,
        float sectionHeightMeters,
        bool showHorizontalSlice,
        int terrainVisualDiagnosticMode,
        Vector4 brushPreview,
        Vector3 terrainColor,
        Vector3 backgroundColor,
        Vector3 sunDirection,
        float sunIntensity)
    {
        if (mode != TerrainVolumeBenchMode.SparseBrick || !TerrainBenchSparseReady)
            return false;

        VkPipeline pipeline = _benchSparsePipeline;

        if (_lastLoggedVolumeBackend != (int)mode)
        {
            _lastLoggedVolumeBackend = (int)mode;
            TerrainDiagnostics.Gpu(
                $"VOLUME_PIPELINE_ACTIVE backend={mode} " +
                "pipeline=SparseBrick-SSBO " +
                "draw=fullscreen-triangle vertices=3 legacyMeshDrawCalls=0 " +
                "rayStep=adaptive-sphere-tracing stepScale=mix(0.75,0.85,smoothstep(40,400,t)) " +
                "minStep=mix(0.15,min(2.5,max(0.5,t*0.004)),smoothstep(20,300,t)); " +
                "horizonMinStep=mix(base,4.0,smoothstep(1050,1250,t)) " +
                "hitEpsilon=mix(0.015,min(0.12,max(0.03,t*0.0005)),smoothstep(20,300,t)) " +
                "bisection=4<250m,3=250..900m,1>900m airPageDda=true pageSize=32m pageExitEpsilon=0.05m " +
                "maxRaySteps=320 farMinStepMax=4m farShading=single-material-no-normalmap-after-300m " +
                "normalSource=central-difference-near,tetrahedral-4tap-far-after-300m");
        }

        int debugFlags = terrainVisualDiagnosticMode;
        if (_lastLoggedVolumeDebugFlags != debugFlags)
        {
            _lastLoggedVolumeDebugFlags = debugFlags;
            TerrainDiagnostics.Gpu(
                $"VOLUME_DEBUG_STATE backend={mode} view={GetTerrainDiagnosticViewName(debugFlags)} " +
                $"viewMode={debugFlags} normalSource=central-difference-near,tetrahedral-4tap-after-300m " +
                "rayStep=adaptive-sphere-tracing stepScaleMax=0.85 minStepMax=4m horizonStart=1050m " +
                "bisectionOneStepAfter=900m airPageDda=true maxRaySteps=320 sampleStride=4m sdfFormat=Q8");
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

        float halfFovRadians = Math.Clamp(cameraFovDegrees, 25f, 110f) *
                                (MathF.PI / 360f);
        float projectionScale = 1f / MathF.Tan(halfFovRadians);

        Span<float> pushConstants = stackalloc float[32]
        {
            yaw, pitch, cameraDistance, projectionScale,
            cameraTarget.X, cameraTarget.Y, cameraTarget.Z, terrainColor.Z,
            _benchBoundsMin.X, _benchBoundsMin.Y, _benchBoundsMin.Z, backgroundColor.X,
            _benchBoundsMax.X, _benchBoundsMax.Y, _benchBoundsMax.Z, backgroundColor.Y,
            _extent.Width, _extent.Height, terrainColor.X, terrainColor.Y,
            sectionHeightMeters, showHorizontalSlice ? 1f : 0f,
            terrainVisualDiagnosticMode,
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

    private static string GetTerrainDiagnosticViewName(int mode) => mode switch
    {
        1 => "material-id",
        2 => "material-unlit",
        3 => "sdf-normal",
        4 => "lighting-only",
        5 => "sample-grid-4m",
        6 => "sdf-q8-sample",
        7 => "raymarch-steps",
        _ => "beauty"
    };

    private VkBuffer UploadStorageBuffer(
        ReadOnlySpan<byte> data,
        out VmaAllocation destinationAllocation,
        string bufferName,
        int destinationCapacityBytes = 0)
    {
        if (data.IsEmpty)
            throw new ArgumentException("Storage buffer payload cannot be empty.", nameof(data));

        long started = Stopwatch.GetTimestamp();
        TerrainDiagnostics.Bench(
            $"GPU_BUFFER_UPLOAD_BEGIN backend=volume buffer={bufferName} bytes={data.Length:N0}");

        int destinationBytes = destinationCapacityBytes == 0 ? data.Length : destinationCapacityBytes;
        if (destinationBytes < data.Length)
            throw new ArgumentOutOfRangeException(nameof(destinationCapacityBytes));

        ByteSize size = ByteSize.Of(data.Length);
        ByteSize destinationSize = ByteSize.Of(destinationBytes);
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
                    Size = destinationSize,
                    Usage = VkBufferUsageFlags.TransferSrcBit |
                            VkBufferUsageFlags.TransferDstBit |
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
                Size = destinationSize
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

    private static int CalculateInitialSparsePageCapacity(
        int allocatedPages,
        uint maxStorageBufferRange)
    {
        int distanceBytesPerPage = TerrainVolumeBenchSnapshot.ValuesPerBrick * sizeof(short);
        int attributeBytesPerPage = TerrainVolumeBenchSnapshot.ValuesPerBrick * sizeof(uint);
        ulong maxPages = Math.Min(
            maxStorageBufferRange / (uint)distanceBytesPerPage,
            maxStorageBufferRange / (uint)attributeBytesPerPage);
        if (maxPages < (ulong)allocatedPages)
            throw new NotSupportedException(
                $"Initial SparseBrick snapshot needs {allocatedPages} pages, but maxStorageBufferRange " +
                $"supports only {maxPages} paired distance/attribute pages.");

        int reservePages = Math.Max(
            SparsePageReserveMinimum,
            checked((int)Math.Ceiling(allocatedPages * 0.10d)));
        long requested = (long)allocatedPages + reservePages;
        return checked((int)Math.Min((ulong)requested, Math.Min(maxPages, (ulong)int.MaxValue)));
    }

    private bool EnsureSparsePageCapacity(int requiredPages)
    {
        if (requiredPages <= _benchPageCapacity)
            return false;

        // QueueTerrainVolumePageUpdates is called once per main-thread frame before
        // RenderFrame drains this queue. Growing with unrecorded page copies would
        // otherwise discard their staging payloads.
        if (_pendingSparsePageUploads.Count != 0)
            throw new InvalidOperationException(
                "SparseBrick page storage cannot grow while page uploads are waiting to be recorded.");

        uint maxStorageBufferRange = unchecked(
            (uint)_physicalDevice.GetProperties().Limits.MaxStorageBufferRange);
        int distanceBytesPerPage = TerrainVolumeBenchSnapshot.ValuesPerBrick * sizeof(short);
        int attributeBytesPerPage = TerrainVolumeBenchSnapshot.ValuesPerBrick * sizeof(uint);
        ulong maxPages = Math.Min(
            maxStorageBufferRange / (uint)distanceBytesPerPage,
            maxStorageBufferRange / (uint)attributeBytesPerPage);
        if ((ulong)requiredPages > maxPages)
            throw new NotSupportedException(
                $"SparseBrick needs {requiredPages} pages, but this device supports at most {maxPages} " +
                "pages within maxStorageBufferRange.");

        long grown = Math.Max(
            requiredPages,
            Math.Max((long)_benchPageCapacity + 256L,
                (long)Math.Ceiling(_benchPageCapacity * 1.5d)));
        int newCapacity = checked((int)Math.Min((ulong)grown, Math.Min(maxPages, (ulong)int.MaxValue)));
        if (newCapacity < requiredPages)
            throw new NotSupportedException("SparseBrick SSBO page capacity cannot be increased enough.");

        int previousCapacity = _benchPageCapacity;
        int newDistanceBytes = checked(newCapacity * distanceBytesPerPage);
        int newAttributeBytes = checked(newCapacity * attributeBytesPerPage);
        VkBuffer newDistance = default;
        VmaAllocation newDistanceAllocation = default;
        VkBuffer newAttributes = default;
        VmaAllocation newAttributesAllocation = default;
        bool newDistanceCreated = false;
        bool newAttributesCreated = false;

        long started = Stopwatch.GetTimestamp();
        _device.WaitIdle();
        foreach (FrameContext frame in _frames)
            ReleaseCompletedSparsePageUploads(frame);

        VkBuffer oldDistance = _benchDistanceBuffer;
        VmaAllocation oldDistanceAllocation = _benchDistanceAllocation;
        VkBuffer oldAttributes = _benchAttributesBuffer;
        VmaAllocation oldAttributesAllocation = _benchAttributesAllocation;
        ByteSize oldDistanceSize = _benchDistanceSize;
        ByteSize oldAttributesSize = _benchAttributesSize;
        int oldPageCapacity = _benchPageCapacity;
        long oldGpuBytes = _benchGpuBytes;

        try
        {
            newDistance = CreateSparsePageStorageBuffer(
                newDistanceBytes, out newDistanceAllocation, "signed-distance-q8");
            newDistanceCreated = true;
            newAttributes = CreateSparsePageStorageBuffer(
                newAttributeBytes, out newAttributesAllocation, "material-flags");
            newAttributesCreated = true;

            CopySparsePageStorage(
                oldDistance, oldAttributes,
                newDistance, newAttributes,
                _benchPageCount);

            _benchDistanceBuffer = newDistance;
            _benchDistanceAllocation = newDistanceAllocation;
            _benchAttributesBuffer = newAttributes;
            _benchAttributesAllocation = newAttributesAllocation;
            _benchDistanceSize = ByteSize.Of(newDistanceBytes);
            _benchAttributesSize = ByteSize.Of(newAttributeBytes);
            _benchPageCapacity = newCapacity;
            _benchGpuBytes = checked(
                TerrainVolumeBenchSnapshot.PageTableLength * sizeof(uint) +
                (long)newDistanceBytes +
                newAttributeBytes);

            // No frame references the old buffers after WaitIdle. Re-point the
            // existing descriptor set before destroying those buffers. Roll the
            // fields and descriptors back if the update wrapper reports a failure.
            try
            {
                UpdateTerrainBenchDescriptors();
            }
            catch
            {
                _benchDistanceBuffer = oldDistance;
                _benchDistanceAllocation = oldDistanceAllocation;
                _benchAttributesBuffer = oldAttributes;
                _benchAttributesAllocation = oldAttributesAllocation;
                _benchDistanceSize = oldDistanceSize;
                _benchAttributesSize = oldAttributesSize;
                _benchPageCapacity = oldPageCapacity;
                _benchGpuBytes = oldGpuBytes;
                try
                {
                    UpdateTerrainBenchDescriptors();
                }
                catch
                {
                    // Keep the new allocations alive if descriptor rollback failed;
                    // freeing a possibly-referenced buffer would create a dangling binding.
                    newDistanceCreated = false;
                    newAttributesCreated = false;
                }
                throw;
            }

            newDistanceCreated = false;
            newAttributesCreated = false;
            _allocator.DestroyBuffer(oldDistance, oldDistanceAllocation);
            _allocator.DestroyBuffer(oldAttributes, oldAttributesAllocation);

            TerrainDiagnostics.Bench(
                $"SPARSE_SSBO_RESIZED previousCapacity={previousCapacity} newCapacity={newCapacity} " +
                $"preservedPages={_benchPageCount} distanceBytes={newDistanceBytes:N0} " +
                $"materialFlagsBytes={newAttributeBytes:N0} " +
                $"elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}");
            return true;
        }
        catch
        {
            if (newDistanceCreated)
                _allocator.DestroyBuffer(newDistance, newDistanceAllocation);
            if (newAttributesCreated)
                _allocator.DestroyBuffer(newAttributes, newAttributesAllocation);
            throw;
        }
    }

    private VkBuffer CreateSparsePageStorageBuffer(
        int byteCount,
        out VmaAllocation allocation,
        string bufferName)
    {
        VkResult result = _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = ByteSize.Of(byteCount),
                Usage = VkBufferUsageFlags.TransferSrcBit |
                        VkBufferUsageFlags.TransferDstBit |
                        VkBufferUsageFlags.StorageBufferBit,
                SharingMode = VkSharingMode.Exclusive
            },
            new VmaAllocationCreateInfo { Usage = VmaMemoryUsage.Auto },
            out VkBuffer buffer,
            out allocation,
            out _);
        if (result != VkResult.Success)
            throw new InvalidOperationException(
                $"SparseBrick {bufferName} growth allocation failed: {result}.");
        return buffer;
    }

    private void CopySparsePageStorage(
        VkBuffer oldDistance,
        VkBuffer oldAttributes,
        VkBuffer newDistance,
        VkBuffer newAttributes,
        int preservedPageCount)
    {
        if (preservedPageCount <= 0)
            return;

        int distanceBytes = checked(
            preservedPageCount * TerrainVolumeBenchSnapshot.ValuesPerBrick * sizeof(short));
        int attributeBytes = checked(
            preservedPageCount * TerrainVolumeBenchSnapshot.ValuesPerBrick * sizeof(uint));

        CommandBuffer[] commandBuffers = new CommandBuffer[1];
        _device.AllocateCommandBuffers(
            new VkCommandBufferAllocateInfo
            {
                CommandPool = _commandPool,
                Level = VkCommandBufferLevel.Primary
            },
            commandBuffers);

        CommandBuffer upload = commandBuffers[0];
        VkFence fence = default;
        bool fenceCreated = false;
        try
        {
            upload.Begin(new VkCommandBufferBeginInfo
            {
                Flags = VkCommandBufferUsageFlags.OneTimeSubmitBit
            });

            VkBufferMemoryBarrier* before = stackalloc VkBufferMemoryBarrier[4];
            before[0] = new VkBufferMemoryBarrier
            {
                SrcAccessMask = VkAccessFlags.ShaderReadBit,
                DstAccessMask = VkAccessFlags.TransferReadBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = oldDistance,
                Offset = ByteSize.Zero,
                Size = ByteSize.Of(distanceBytes)
            };
            before[1] = new VkBufferMemoryBarrier
            {
                SrcAccessMask = VkAccessFlags.ShaderReadBit,
                DstAccessMask = VkAccessFlags.TransferReadBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = oldAttributes,
                Offset = ByteSize.Zero,
                Size = ByteSize.Of(attributeBytes)
            };
            before[2] = new VkBufferMemoryBarrier
            {
                SrcAccessMask = VkAccessFlags.None,
                DstAccessMask = VkAccessFlags.TransferWriteBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = newDistance,
                Offset = ByteSize.Zero,
                Size = ByteSize.Of(distanceBytes)
            };
            before[3] = new VkBufferMemoryBarrier
            {
                SrcAccessMask = VkAccessFlags.None,
                DstAccessMask = VkAccessFlags.TransferWriteBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = newAttributes,
                Offset = ByteSize.Zero,
                Size = ByteSize.Of(attributeBytes)
            };
            upload.PipelineBarrier(
                VkPipelineStageFlags.FragmentShaderBit,
                VkPipelineStageFlags.TransferBit,
                VkDependencyFlags.None,
                [],
                new ReadOnlySpan<VkBufferMemoryBarrier>(before, 4),
                []);

            VkBufferCopy distanceCopy = new()
            {
                SrcOffset = ByteSize.Zero,
                DstOffset = ByteSize.Zero,
                Size = ByteSize.Of(distanceBytes)
            };
            VkBufferCopy attributeCopy = new()
            {
                SrcOffset = ByteSize.Zero,
                DstOffset = ByteSize.Zero,
                Size = ByteSize.Of(attributeBytes)
            };
            upload.CopyBuffer(oldDistance, newDistance, [distanceCopy]);
            upload.CopyBuffer(oldAttributes, newAttributes, [attributeCopy]);

            VkBufferMemoryBarrier* after = stackalloc VkBufferMemoryBarrier[2];
            after[0] = new VkBufferMemoryBarrier
            {
                SrcAccessMask = VkAccessFlags.TransferWriteBit,
                DstAccessMask = VkAccessFlags.ShaderReadBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = newDistance,
                Offset = ByteSize.Zero,
                Size = ByteSize.Of(distanceBytes)
            };
            after[1] = new VkBufferMemoryBarrier
            {
                SrcAccessMask = VkAccessFlags.TransferWriteBit,
                DstAccessMask = VkAccessFlags.ShaderReadBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = newAttributes,
                Offset = ByteSize.Zero,
                Size = ByteSize.Of(attributeBytes)
            };
            upload.PipelineBarrier(
                VkPipelineStageFlags.TransferBit,
                VkPipelineStageFlags.FragmentShaderBit,
                VkDependencyFlags.None,
                [],
                new ReadOnlySpan<VkBufferMemoryBarrier>(after, 2),
                []);
            upload.End();

            fence = _device.CreateFence(VkFenceCreateFlags.None, null);
            fenceCreated = true;
            _graphicsQueue.Submit([], [], [upload], [], fence);
            _device.WaitForFence(fence, -1);
        }
        finally
        {
            if (fenceCreated)
                _device.DestroyFence(fence, null);
        }
    }

    private void CreateTerrainBenchDescriptors()
    {
        const int storageBindingCount = 4;
        const int sampledImageCount = 3;
        const int bindingCount = storageBindingCount + sampledImageCount;

        VkDescriptorSetLayoutBinding* bindings =
            stackalloc VkDescriptorSetLayoutBinding[bindingCount];
        for (int i = 0; i < storageBindingCount; i++)
        {
            bindings[i] = new VkDescriptorSetLayoutBinding
            {
                Binding = i,
                DescriptorType = VkDescriptorType.StorageBuffer,
                DescriptorCount = 1,
                StageFlags = VkShaderStageFlags.FragmentBit
            };
        }
        for (int i = 0; i < sampledImageCount; i++)
        {
            bindings[storageBindingCount + i] = new VkDescriptorSetLayoutBinding
            {
                Binding = storageBindingCount + i,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                DescriptorCount = 1,
                StageFlags = VkShaderStageFlags.FragmentBit
            };
        }

        _benchDescriptorSetLayout = _device.CreateDescriptorSetLayout(
            new VkDescriptorSetLayoutCreateInfo
            {
                BindingCount = bindingCount,
                Bindings = bindings
            },
            null);
        _benchDescriptorSetLayoutCreated = true;

        VkDescriptorPoolSize* poolSizes = stackalloc VkDescriptorPoolSize[2];
        poolSizes[0] = new VkDescriptorPoolSize
        {
            Type = VkDescriptorType.StorageBuffer,
            DescriptorCount = storageBindingCount
        };
        poolSizes[1] = new VkDescriptorPoolSize
        {
            Type = VkDescriptorType.CombinedImageSampler,
            DescriptorCount = sampledImageCount
        };
        _benchDescriptorPool = _device.CreateDescriptorPool(
            new VkDescriptorPoolCreateInfo
            {
                MaxSets = 1,
                PoolSizeCount = 2,
                PoolSizes = poolSizes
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
            Buffer = _benchMarkerBuffer,
            Offset = ByteSize.Zero,
            Range = _benchMarkerSize
        };

        VkDescriptorImageInfo* imageInfos = stackalloc VkDescriptorImageInfo[3];
        imageInfos[0] = new VkDescriptorImageInfo
        {
            Sampler = _terrainPbrSampler,
            ImageView = _terrainPbrAlbedoView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal
        };
        imageInfos[1] = new VkDescriptorImageInfo
        {
            Sampler = _terrainPbrSampler,
            ImageView = _terrainPbrNormalView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal
        };
        imageInfos[2] = new VkDescriptorImageInfo
        {
            Sampler = _terrainPbrSampler,
            ImageView = _terrainPbrSurfaceView,
            ImageLayout = VkImageLayout.ShaderReadOnlyOptimal
        };

        VkWriteDescriptorSet* writes = stackalloc VkWriteDescriptorSet[7];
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
        for (int i = 0; i < 3; i++)
        {
            writes[4 + i] = new VkWriteDescriptorSet
            {
                DstSet = _benchDescriptorSet,
                DstBinding = 4 + i,
                DescriptorCount = 1,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                ImageInfo = &imageInfos[i]
            };
        }

        _device.UpdateDescriptorSets(
            new ReadOnlySpan<VkWriteDescriptorSet>(writes, 7),
            []);
    }

    private ByteSize _benchPageTableSize;
    private ByteSize _benchDistanceSize;
    private ByteSize _benchAttributesSize;
    private ByteSize _benchMarkerSize;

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
            // The fullscreen raymarch always shades the pixel; gl_FragDepth stores
            // the SDF hit distance for the later instanced geometry pass.
            DepthTestEnable = true,
            DepthWriteEnable = true,
            DepthCompareOp = VkCompareOp.Always,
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

    internal static byte[] BuildTerrainVolumeFragmentShader()
    {
        byte[] dimensionDefinitions = Encoding.UTF8.GetBytes(
            $"#define BENCH_PAGE_COUNT_X {TerrainVolumeBenchSnapshot.PageCountX}\n" +
            $"#define BENCH_PAGE_COUNT_Y {TerrainVolumeBenchSnapshot.PageCountY}\n" +
            $"#define BENCH_PAGE_COUNT_Z {TerrainVolumeBenchSnapshot.PageCountZ}\n" +
            $"#define BENCH_SAMPLE_COUNT_X {TerrainVolumeBenchSnapshot.SampleCountX}\n" +
            $"#define BENCH_SAMPLE_COUNT_Y {TerrainVolumeBenchSnapshot.SampleCountY}\n" +
            $"#define BENCH_SAMPLE_COUNT_Z {TerrainVolumeBenchSnapshot.SampleCountZ}\n" +
            $"#define BENCH_SAMPLE_STRIDE {TerrainVolumeBenchSnapshot.SampleStride}\n");
        byte[] pageTableDeclaration = Encoding.UTF8.GetBytes(
            "layout(set=0,binding=0,std430) readonly buffer BenchPageTable { uint benchPageTable[]; };\n");
        byte[] attributeDeclaration = Encoding.UTF8.GetBytes(
            "layout(set=0,binding=2,std430) readonly buffer BenchAttributeBuffer { uint benchAttributes[]; };\n");
        byte[] markerDeclaration = Encoding.UTF8.GetBytes(
            "layout(set=0,binding=3,std430) readonly buffer TerrainEditMarkerBuffer { vec4 terrainEditMarkers[]; };\n" +
            $"const int TERRAIN_AI_VISION_SETTINGS_INDEX = {TerrainAiVisionSettingsVectorIndex};\n" +
            $"const int TERRAIN_AI_VISION_TIME_INDEX = {TerrainAiVisionTimeVectorIndex};\n");
        byte[] terrainPbrTextureDeclarations = Encoding.UTF8.GetBytes(
            "layout(set=0,binding=4) uniform sampler2DArray terrainAlbedoArray;\n" +
            "layout(set=0,binding=5) uniform sampler2DArray terrainNormalArray;\n" +
            "layout(set=0,binding=6) uniform sampler2DArray terrainSurfaceArray;\n");
        byte[] pushDeclaration = Encoding.UTF8.GetBytes(
            "layout(push_constant) uniform BenchPush { vec4 camera; vec4 target; vec4 boundsMin; vec4 boundsMax; vec4 viewport; vec4 section; vec4 brush; vec4 sun; } pc;\n" +
            "layout(location=0) out vec4 outColor;\n");
        byte[] sparseBackend = ReadEmbeddedResource(
            "RimClone.Engine.Terrain.Shaders.TerrainVolumeSparseBrick.frag");
        byte[] common = ReadEmbeddedResource(
            "RimClone.Engine.Terrain.Shaders.TerrainVolumeRaymarch.frag");

        byte[] versionBytes = Encoding.UTF8.GetBytes("#version 450\n");
        int length = checked(
            versionBytes.Length +
            dimensionDefinitions.Length +
            pageTableDeclaration.Length +
            attributeDeclaration.Length +
            markerDeclaration.Length +
            terrainPbrTextureDeclarations.Length +
            pushDeclaration.Length +
            sparseBackend.Length +
            common.Length);
        byte[] result = new byte[length];
        int offset = 0;

        Append(versionBytes);
        Append(dimensionDefinitions);
        Append(pageTableDeclaration);
        Append(attributeDeclaration);
        Append(markerDeclaration);
        Append(terrainPbrTextureDeclarations);
        Append(pushDeclaration);
        Append(sparseBackend);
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
            if (upload.PageTableUpdateCount > 0)
                _allocator.DestroyBuffer(upload.PageTableStaging, upload.PageTableAllocation);
        }

        while (_pendingSparseMarkerUploads.Count > 0)
        {
            PendingSparseMarkerUpload marker = _pendingSparseMarkerUploads.Dequeue();
            _allocator.DestroyBuffer(marker.Staging, marker.Allocation);
        }
    }

    private void DestroyTerrainVolumeBenchResources()
    {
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

        DestroyTerrainPbrTextures();

        if (_benchMarkerCreated)
        {
            _allocator.DestroyBuffer(_benchMarkerBuffer, _benchMarkerAllocation);
            _benchMarkerCreated = false;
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
        _benchMarkerBuffer = default;
        _benchDescriptorSet = default;
        _benchSourceVersion = -1;
        _benchPageCount = 0;
        _benchPageCapacity = 0;
        _benchGpuBytes = 0;
        _benchMarkerBytes = 0;
        _terrainPbrGpuBytes = 0;
        _benchStorageReady = false;
    }

    private void SetTerrainBenchBufferSizes(int pageTableBytes, int distanceBytes, int attributeBytes)
    {
        _benchPageTableSize = ByteSize.Of(pageTableBytes);
        _benchDistanceSize = ByteSize.Of(distanceBytes);
        _benchAttributesSize = ByteSize.Of(attributeBytes);
        _benchMarkerSize = ByteSize.Of(TerrainEditMarkerBytes);
    }
}
