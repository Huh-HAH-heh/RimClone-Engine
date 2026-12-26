using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;

using Brutal;
using Brutal.Memory;
using Brutal.ShaderCApi;
using Brutal.Strings;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;

using RimClone.Engine.Diagnostics;
using RimClone.Engine.Graphics;

namespace RimClone.Engine.Terrain;

/// <summary>
/// Fixed 64^3 GPU SDF work volume used to validate the density pipeline before
/// replacing the world residency model with moving 3D clipmaps.
/// The two R32_SFLOAT images are ping-ponged for brush operations.
/// </summary>
internal sealed unsafe class TerrainGpuDensityStorage : IDisposable
{
    private const int VolumeSize = 64;
    private const int ClipmapVolumeSize = TerrainClipmap3D.SamplesPerAxis;
    private const int LocalSize = 4;
    private const int VoxelCount = VolumeSize * VolumeSize * VolumeSize;
    private const int ClipmapVoxelCount = ClipmapVolumeSize * ClipmapVolumeSize * ClipmapVolumeSize;
    private const int ValidationVolumeSlots = 6;
    private const int ClipmapFineReadbackOffset =
        ValidationVolumeSlots * VoxelCount * sizeof(float);
    private const int ClipmapCoarseReadbackOffset =
        ClipmapFineReadbackOffset + ClipmapVoxelCount * sizeof(float);
    private const int ReadbackBytes =
        ClipmapCoarseReadbackOffset + ClipmapVoxelCount * sizeof(float);
    private const float DensitySpacing = 1f;
    private const float DensityValidationTolerance = 0.02f;

    private const int BaseReadbackSlot = 0;
    private const int OverlapXReadbackSlot = 1;
    private const int OverlapYReadbackSlot = 2;
    private const int OverlapZReadbackSlot = 3;
    private const int RaiseLowerReadbackSlot = 4;
    private const int RaiseOnlyReadbackSlot = 5;

    private static readonly Vector3 WorldOrigin = new(-2304f, 0f, -2304f);
    private const float WorldWidth = TerrainWorldData.WorldSizeMeters;
    private const float WorldDepth = TerrainWorldData.WorldSizeMeters;
    private const float WorldHeight = TerrainWorldData.WorldHeightMeters;

    // This diagnostic brick crosses the central surface and the lower/middle/upper caves.
    private static readonly Vector3 FirstSampleOrigin = new(-32f, 40f, -32f);
    private static readonly Vector3 OverlapSampleOriginX = new(0f, 40f, -32f);
    private static readonly Vector3 OverlapSampleOriginY = new(-32f, 72f, -32f);
    private static readonly Vector3 OverlapSampleOriginZ = new(-32f, 40f, 0f);
    private static readonly Vector3 ValidationBrushCenter = new(24f, 90f, 24f);
    private const float ValidationBrushRadius = 8f;
    private const float ValidationBrushStrength = 0.125f;

    private readonly DeviceEx _device;
    private readonly VmaAllocator _allocator;
    private readonly TerrainGpuSurfaceNets _surfaceNets;

    private readonly TerrainClipmap3D _clipmap = new(WorldOrigin);
    private readonly VkImage[] _images = new VkImage[2];
    private readonly VmaAllocation[] _imageAllocations = new VmaAllocation[2];
    private readonly VkImageView[] _views = new VkImageView[2];
    private readonly VkImage[] _clipmapImages = new VkImage[2];
    private readonly VmaAllocation[] _clipmapImageAllocations = new VmaAllocation[2];
    private readonly VkImageView[] _clipmapViews = new VkImageView[2];
    private readonly VkImage[] _clipmapScratchImages = new VkImage[2];
    private readonly VmaAllocation[] _clipmapScratchAllocations = new VmaAllocation[2];
    private readonly VkImageView[] _clipmapScratchViews = new VkImageView[2];
    private readonly VkDescriptorSet[] _descriptorSets = new VkDescriptorSet[8];

    private VkDescriptorSetLayout _descriptorSetLayout;
    private VkDescriptorPool _descriptorPool;
    private VkPipelineLayout _pipelineLayout;
    private VkPipeline _computePipeline;

    private VkBuffer _readbackBuffer;
    private VmaAllocation _readbackAllocation;
    private float* _readbackMapped;
    private float[]? _baselineDensity;

    private readonly ConcurrentQueue<TerrainFastLodEdit> _pendingBrushes = new();
    private readonly ConcurrentQueue<TerrainFastLodEdit> _incomingClipmapEdits = new();
    private readonly List<TerrainFastLodEdit> _committedClipmapEdits = new(128);
    private readonly List<TerrainFastLodEdit> _pendingClipmapEdits = new(16);
    private long _lastQueuedBrushId;
    private long _brushReadbackSerial;
    private long _validationFrameSerial;
    private int _activeImage;
    private bool _initialized;
    private bool _validationPending;
    private bool _validationCompleted;
    private Task? _validationTask;
    private bool _brushReadbackPending;
    private bool _brushReadbackNeedsSubmit;
    private bool _clipmapImagesInitialized;
    private bool _clipmapValidationCaptured;
    private bool _validationPassed;
    private TerrainClipmapLevelUpdate _validationFineLevel;
    private TerrainClipmapLevelUpdate _validationCoarseLevel;
    private bool _disposed;

    private struct DensityPushConstants
    {
        public int Mode;
        public int SizeX;
        public int SizeY;
        public int SizeZ;
        public Vector4 SampleOriginStep;
        public Vector4 WorldOriginWidth;
        public Vector4 WorldDepthHeight;
        public Vector4 BrushCenterRadius;
        public Vector4 BrushStrength;
        public int DestinationOffsetX;
        public int DestinationOffsetY;
        public int DestinationOffsetZ;
        public int DestinationOffsetPadding;
        public int ClipmapRingX;
        public int ClipmapRingY;
        public int ClipmapRingZ;
        public int ClipmapRingFlags;
    }

    public bool ValidationPending => _validationPending;
    public bool DensityValidationPassed => _validationCompleted && _validationPassed;
    public bool BrushReadbackPending => _brushReadbackPending;

    public void RecordSurfaceVisibility(
        CommandBuffer commandBuffer,
        Vector3 cameraTarget,
        float yaw,
        float pitch,
        float cameraDistance,
        float aspectRatio,
        float planetRadiusMeters)
    {
        if (!DensityValidationPassed)
            return;

        _surfaceNets.RecordCulling(
            commandBuffer,
            cameraTarget,
            yaw,
            pitch,
            cameraDistance,
            aspectRatio,
            planetRadiusMeters);
    }

    public int DrawSurfaceNets(
        CommandBuffer commandBuffer,
        VkPipeline terrainPipeline,
        int frameIndex,
        long recordingFrameSerial)
    {
        // Do not expose meshes built from density data until the GPU field has
        // passed its startup readback, brush, feature and boundary checks.
        if (!DensityValidationPassed)
            return 0;

        return _surfaceNets.DrawIndirect(
            commandBuffer, terrainPipeline, frameIndex, recordingFrameSerial);
    }

    public TerrainGpuDensityStorage(
        DeviceEx device,
        PhysicalDevice physicalDevice,
        VmaAllocator allocator,
        int maxDrawIndirectCount,
        bool multiDrawIndirectEnabled)
    {
        _device = device;
        _allocator = allocator;

        VkFormat format = physicalDevice.FindSupportedFormat(
            [(VkFormat)100],
            VkImageTiling.Optimal,
            VkFormatFeatureFlags.StorageImageBit | VkFormatFeatureFlags.TransferSrcBit);

        if (format == VkFormat.Undefined)
            throw new NotSupportedException(
                "The selected Vulkan device does not support R32_SFLOAT storage images with transfer-source usage.");

        CreateImages(format);
        CreateDescriptors();
        CreateComputePipeline();
        CreateReadbackBuffer();
        _surfaceNets = new TerrainGpuSurfaceNets(
            _device, _allocator,
            _views[0], _views[1],
            _clipmapViews[0], _clipmapViews[1],
            maxDrawIndirectCount, multiDrawIndirectEnabled);

        TerrainDiagnostics.Gpu(
            $"DENSITY_GPU_READY volume={VolumeSize}x{VolumeSize}x{VolumeSize} " +
            $"format=R32_SFLOAT imageBytes={VoxelCount * sizeof(float) * 2} " +
            $"readbackBytes={ReadbackBytes} sampleOrigin={FirstSampleOrigin} " +
            "mode=3d-storage-image pingPong=true");
    }

    private void CreateImages(VkFormat format)
    {
        VkImageSubresourceRange range = new()
        {
            AspectMask = VkImageAspectFlags.ColorBit,
            BaseMipLevel = 0,
            LevelCount = 1,
            BaseArrayLayer = 0,
            LayerCount = 1
        };

        for (int i = 0; i < 6; i++)
        {
            VkImageCreateInfo imageInfo = new()
            {
                ImageType = VkImageType._3D,
                Format = format,
                Extent = new VkExtent3D
                {
                    Width = i < 2 ? VolumeSize : ClipmapVolumeSize,
                    Height = i < 2 ? VolumeSize : ClipmapVolumeSize,
                    Depth = i < 2 ? VolumeSize : ClipmapVolumeSize
                },
                MipLevels = 1,
                ArrayLayers = 1,
                Samples = VkSampleCountFlags._1Bit,
                Tiling = VkImageTiling.Optimal,
                Usage = VkImageUsageFlags.StorageBit | VkImageUsageFlags.TransferSrcBit,
                SharingMode = VkSharingMode.Exclusive,
                InitialLayout = VkImageLayout.Undefined
            };

            VkResult result = _allocator.CreateImage(
                imageInfo,
                new VmaAllocationCreateInfo { Usage = VmaMemoryUsage.Auto },
                out VkImage image,
                out VmaAllocation allocation,
                out _);

            if (result != VkResult.Success)
                throw new InvalidOperationException(
                    $"GPU density clipmap image allocation failed for slot {i}: {result}.");

            VkImageView view = _device.CreateImageView(
                new VkImageViewCreateInfo
                {
                    Image = image,
                    ViewType = VkImageViewType._3D,
                    Format = format,
                    SubresourceRange = range
                },
                null);

            if (i < 2)
            {
                _images[i] = image;
                _imageAllocations[i] = allocation;
                _views[i] = view;
            }
            else if (i < 4)
            {
                int level = i - 2;
                _clipmapImages[level] = image;
                _clipmapImageAllocations[level] = allocation;
                _clipmapViews[level] = view;
            }
            else
            {
                int level = i - 4;
                _clipmapScratchImages[level] = image;
                _clipmapScratchAllocations[level] = allocation;
                _clipmapScratchViews[level] = view;
            }
        }
    }

    private void CreateDescriptors()
    {
        VkDescriptorSetLayoutBinding* bindings = stackalloc VkDescriptorSetLayoutBinding[2];
        bindings[0] = new VkDescriptorSetLayoutBinding
        {
            Binding = 0,
            DescriptorType = VkDescriptorType.StorageImage,
            DescriptorCount = 1,
            StageFlags = VkShaderStageFlags.ComputeBit
        };
        bindings[1] = new VkDescriptorSetLayoutBinding
        {
            Binding = 1,
            DescriptorType = VkDescriptorType.StorageImage,
            DescriptorCount = 1,
            StageFlags = VkShaderStageFlags.ComputeBit
        };

        _descriptorSetLayout = _device.CreateDescriptorSetLayout(
            new VkDescriptorSetLayoutCreateInfo
            {
                BindingCount = 2,
                Bindings = bindings
            },
            null);

        VkDescriptorPoolSize poolSize = new()
        {
            Type = VkDescriptorType.StorageImage,
            DescriptorCount = 16
        };
        _descriptorPool = _device.CreateDescriptorPool(
            new VkDescriptorPoolCreateInfo
            {
                MaxSets = 8,
                PoolSizeCount = 1,
                PoolSizes = &poolSize
            },
            null);

        VkDescriptorSetLayout* layouts = stackalloc VkDescriptorSetLayout[8];
        for (int i = 0; i < 8; i++)
            layouts[i] = _descriptorSetLayout;
        _device.AllocateDescriptorSets(
            new VkDescriptorSetAllocateInfo
            {
                DescriptorPool = _descriptorPool,
                DescriptorSetCount = 8,
                SetLayouts = layouts
            },
            _descriptorSets);

        // 0/1: legacy validation ping-pong.
        // 2/5: in-place clipmap edits.
        // 3/6: canonical clipmap -> scratch (Smooth).
        // 4/7: scratch -> canonical copy-back.
        Span<VkDescriptorImageInfo> imageInfos = stackalloc VkDescriptorImageInfo[16];
        imageInfos[0] = new VkDescriptorImageInfo { ImageView = _views[1], ImageLayout = VkImageLayout.General };
        imageInfos[1] = new VkDescriptorImageInfo { ImageView = _views[0], ImageLayout = VkImageLayout.General };
        imageInfos[2] = new VkDescriptorImageInfo { ImageView = _views[0], ImageLayout = VkImageLayout.General };
        imageInfos[3] = new VkDescriptorImageInfo { ImageView = _views[1], ImageLayout = VkImageLayout.General };

        for (int level = 0; level < 2; level++)
        {
            int first = 4 + level * 6;
            imageInfos[first + 0] = new VkDescriptorImageInfo
            {
                ImageView = _clipmapViews[level],
                ImageLayout = VkImageLayout.General
            };
            imageInfos[first + 1] = new VkDescriptorImageInfo
            {
                ImageView = _clipmapViews[level],
                ImageLayout = VkImageLayout.General
            };
            imageInfos[first + 2] = new VkDescriptorImageInfo
            {
                ImageView = _clipmapViews[level],
                ImageLayout = VkImageLayout.General
            };
            imageInfos[first + 3] = new VkDescriptorImageInfo
            {
                ImageView = _clipmapScratchViews[level],
                ImageLayout = VkImageLayout.General
            };
            imageInfos[first + 4] = new VkDescriptorImageInfo
            {
                ImageView = _clipmapScratchViews[level],
                ImageLayout = VkImageLayout.General
            };
            imageInfos[first + 5] = new VkDescriptorImageInfo
            {
                ImageView = _clipmapViews[level],
                ImageLayout = VkImageLayout.General
            };
        }

        Span<VkWriteDescriptorSet> writes = stackalloc VkWriteDescriptorSet[16];
        fixed (VkDescriptorImageInfo* imageInfoPointer = imageInfos)
        {
            for (int i = 0; i < writes.Length; i++)
            {
                writes[i] = new VkWriteDescriptorSet
                {
                    DstSet = _descriptorSets[i / 2],
                    DstBinding = i % 2,
                    DescriptorCount = 1,
                    DescriptorType = VkDescriptorType.StorageImage,
                    ImageInfo = imageInfoPointer + i
                };
            }

            _device.UpdateDescriptorSets(writes, []);
        }
    }

    private void CreateComputePipeline()
    {
        VkDescriptorSetLayout* layouts = stackalloc VkDescriptorSetLayout[1];
        layouts[0] = _descriptorSetLayout;

        VkPushConstantRange pushRange = new()
        {
            StageFlags = VkShaderStageFlags.ComputeBit,
            Offset = (ByteSize32)0,
            Size = (ByteSize32)sizeof(DensityPushConstants)
        };

        _pipelineLayout = _device.CreatePipelineLayout(
            new VkPipelineLayoutCreateInfo
            {
                SetLayoutCount = 1,
                SetLayouts = layouts,
                PushConstantRangeCount = 1,
                PushConstantRanges = &pushRange
            },
            null);

        using var stream = typeof(TerrainGpuDensityStorage).Assembly.GetManifestResourceStream(
            "RimClone.Engine.Terrain.Shaders.TerrainDensity.comp")
            ?? throw new InvalidOperationException("Embedded TerrainDensity.comp shader was not found.");

        byte[] source = new byte[checked((int)stream.Length)];
        stream.ReadExactly(source);

        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();
        using var spirv = compiler.Compile(
            source,
            ShaderKind.ComputeShader,
            "terrain-density"u8,
            "main"u8,
            options);

        VkShaderModule module = ShaderModuleExtensions.FromSpirv(
            _device,
            new ReadOnlySpan<byte>(spirv.GetBytes(), checked((int)spirv.GetLength())),
            null);

        try
        {
            VkComputePipelineCreateInfo pipelineInfo = new()
            {
                Stage = Presets.ShaderStage.Compute(module),
                Layout = _pipelineLayout,
                BasePipelineIndex = -1
            };

            Span<VkPipeline> pipelines = stackalloc VkPipeline[1];
            VkResult result = _device.CreateComputePipelines(
                VkPipelineCache.NullHandle,
                [pipelineInfo],
                null,
                pipelines);

            if (result != VkResult.Success)
                throw new InvalidOperationException($"GPU density compute pipeline creation failed: {result}.");

            _computePipeline = pipelines[0];
        }
        finally
        {
            _device.DestroyShaderModule(module, null);
        }
    }

    private void CreateReadbackBuffer()
    {
        VkResult result = _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = ByteSize.Of(ReadbackBytes),
                Usage = VkBufferUsageFlags.TransferDstBit,
                SharingMode = VkSharingMode.Exclusive
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessRandomBit |
                        VmaAllocationCreateFlags.MappedBit
            },
            out _readbackBuffer,
            out _readbackAllocation,
            out VmaAllocationInfo allocationInfo);

        if (result != VkResult.Success)
            throw new InvalidOperationException($"GPU density readback buffer allocation failed: {result}.");

        _readbackMapped = (float*)allocationInfo.PMappedData;
        if (_readbackMapped == null)
            throw new InvalidOperationException("GPU density readback buffer was not persistently mapped.");
    }

    public void QueueBrushes(ReadOnlySpan<TerrainFastLodEdit> edits)
    {
        foreach (TerrainFastLodEdit edit in edits)
        {
            if (edit.Id <= _lastQueuedBrushId)
                continue;

            _lastQueuedBrushId = edit.Id;
            if (edit.CommittedSourceVersion <= 0 ||
                edit.SampleBounds.IsEmpty ||
                edit.Mode == TerrainLodFastEditMode.Paint)
                continue;

            // Keep the committed operation log so newly exposed toroidal cells
            // can be reconstructed from the procedural field plus all edits.
            _incomingClipmapEdits.Enqueue(edit);
            _pendingBrushes.Enqueue(edit);
        }
    }

    public void Record(
        CommandBuffer commandBuffer,
        int recordingFrameIndex,
        long recordingFrameSerial,
        long completedFrameSerial0,
        long completedFrameSerial1,
        Vector3 clipmapFocusPosition)
    {
        _surfaceNets.CollectCompleted(completedFrameSerial0, completedFrameSerial1);
        if (_validationPending)
        {
            // Keep the captured clipmap mapping immutable while the CPU reference
            // checks the mapped GPU readback on a worker thread.
            _surfaceNets.RecordPendingRemovals(
                commandBuffer, recordingFrameIndex, recordingFrameSerial,
                completedFrameSerial0, completedFrameSerial1);
            return;
        }

        Span<TerrainClipmapRegion> fineRegions =
            stackalloc TerrainClipmapRegion[TerrainClipmap3D.RegionCapacity];
        Span<TerrainClipmapRegion> coarseRegions =
            stackalloc TerrainClipmapRegion[TerrainClipmap3D.RegionCapacity];
        TerrainClipmapUpdate clipmapUpdate = _clipmap.Update(
            clipmapFocusPosition, fineRegions, coarseRegions);
        if (!_clipmapValidationCaptured &&
            clipmapUpdate.Fine.FullRefresh &&
            clipmapUpdate.Coarse.FullRefresh)
        {
            _validationFineLevel = clipmapUpdate.Fine;
            _validationCoarseLevel = clipmapUpdate.Coarse;
            _clipmapValidationCaptured = true;
        }

        if (_validationCompleted && !_validationPassed)
        {
            _surfaceNets.RecordPendingRemovals(
                commandBuffer, recordingFrameIndex, recordingFrameSerial,
                completedFrameSerial0, completedFrameSerial1);
            return;
        }

        Span<bool> dirtyClipmapPages = stackalloc bool[16];
        dirtyClipmapPages.Clear();
        RecordClipmapDensityUpdates(
            commandBuffer, clipmapUpdate, fineRegions, coarseRegions, dirtyClipmapPages);

        if (!_initialized)
        {
            if (!_clipmapValidationCaptured)
                throw new InvalidOperationException(
                    "GPU density validation cannot start before both clipmap levels have been initialized.");

            RecordInitialGeneration(commandBuffer);
            _initialized = true;
            return;
        }

        if (_validationPending)
        {
            _surfaceNets.RecordPendingRemovals(
                commandBuffer, recordingFrameIndex, recordingFrameSerial,
                completedFrameSerial0, completedFrameSerial1);
            return;
        }

        bool applied = false;
        while (_pendingBrushes.TryDequeue(out TerrainFastLodEdit edit))
        {
            if (!IntersectsWorkVolume(edit.Stroke, edit.Mode))
            {
                TerrainDiagnostics.Gpu(
                    $"DENSITY_GPU_BRUSH_SKIPPED id={edit.Id} reason=outside-validation-volume " +
                    $"center={edit.Stroke.Center} radius={edit.Stroke.RadiusMeters:0.###}");
                continue;
            }

            // Keep the old fixed volume only as a diagnostic/reference path.
            // Rendered geometry now comes exclusively from the 1 m / 2 m rings.
            RecordBrush(commandBuffer, edit);
            applied = true;
        }

        if (applied)
        {
            RecordReadback(commandBuffer);
            _brushReadbackPending = true;
            _brushReadbackNeedsSubmit = true;
        }

        _surfaceNets.RecordPendingRebuilds(commandBuffer);
        _surfaceNets.RecordPendingRemovals(
            commandBuffer, recordingFrameIndex, recordingFrameSerial,
            completedFrameSerial0, completedFrameSerial1);
    }

    private void RecordClipmapDensityUpdates(
        CommandBuffer commandBuffer,
        in TerrainClipmapUpdate update,
        ReadOnlySpan<TerrainClipmapRegion> fineRegions,
        ReadOnlySpan<TerrainClipmapRegion> coarseRegions,
        Span<bool> dirtyPages)
    {
        // Transfer new commits to render-thread-owned lists without locks.
        while (_incomingClipmapEdits.TryDequeue(out TerrainFastLodEdit incomingEdit))
        {
            _pendingClipmapEdits.Add(incomingEdit);
        }

        if (!_clipmapImagesInitialized)
        {
            Span<VkImageMemoryBarrier> initialBarriers = stackalloc VkImageMemoryBarrier[4];
            for (int level = 0; level < 2; level++)
            {
                initialBarriers[level] = CreateImageBarrier(
                    _clipmapImages[level],
                    VkImageLayout.Undefined,
                    VkImageLayout.General,
                    VkAccessFlags.None,
                    VkAccessFlags.ShaderWriteBit);
                initialBarriers[level + 2] = CreateImageBarrier(
                    _clipmapScratchImages[level],
                    VkImageLayout.Undefined,
                    VkImageLayout.General,
                    VkAccessFlags.None,
                    VkAccessFlags.ShaderWriteBit);
            }

            commandBuffer.PipelineBarrier(
                VkPipelineStageFlags.TopOfPipeBit,
                VkPipelineStageFlags.ComputeShaderBit,
                VkDependencyFlags.None,
                [],
                [],
                initialBarriers);
            _clipmapImagesInitialized = true;
        }

        // Mark only pages whose density / halo support intersects changed slabs.
        for (int i = 0; i < update.Fine.RegionCount; i++)
            MarkDirtyPagesForRegion(fineRegions[i], update.Fine, 0, dirtyPages);
        for (int i = 0; i < update.Coarse.RegionCount; i++)
            MarkDirtyPagesForRegion(coarseRegions[i], update.Coarse, 8, dirtyPages);

        // First rebuild each exposed slab from the base field and the old
        // committed log. Fresh edits are then applied once to the complete
        // updated ring, so Smooth never reads stale wrapped texels and no
        // stroke is applied twice to newly exposed samples.
        if (update.Fine.RegionCount > 0)
        {
            for (int i = 0; i < update.Fine.RegionCount; i++)
                DispatchClipmapRegion(
                    commandBuffer, 0, TerrainClipmap3D.FineSpacingMeters,
                    fineRegions[i], update.Fine.RingX, update.Fine.RingY, update.Fine.RingZ,
                    mode: 0, descriptorSet: 2, stroke: default);

            BarrierForCompute(commandBuffer, _clipmapImages[0]);
            ReplayCommittedEditsIntoRegions(
                commandBuffer, 0, update.Fine,
                fineRegions[..update.Fine.RegionCount]);

            TerrainDiagnostics.Gpu(
                $"CLIPMAP_DENSITY_UPDATE level=0 spacing=1m origin=({update.Fine.OriginSampleX}," +
                $"{update.Fine.OriginSampleY},{update.Fine.OriginSampleZ}) ring=({update.Fine.RingX}," +
                $"{update.Fine.RingY},{update.Fine.RingZ}) delta=({update.Fine.DeltaCellsX}," +
                $"{update.Fine.DeltaCellsY},{update.Fine.DeltaCellsZ}) boxes={update.Fine.RegionCount} " +
                $"samples={update.Fine.UpdatedSamples} full={update.Fine.FullRefresh}");
        }

        if (update.Coarse.RegionCount > 0)
        {
            for (int i = 0; i < update.Coarse.RegionCount; i++)
                DispatchClipmapRegion(
                    commandBuffer, 1, TerrainClipmap3D.CoarseSpacingMeters,
                    coarseRegions[i], update.Coarse.RingX, update.Coarse.RingY, update.Coarse.RingZ,
                    mode: 0, descriptorSet: 5, stroke: default);

            BarrierForCompute(commandBuffer, _clipmapImages[1]);
            ReplayCommittedEditsIntoRegions(
                commandBuffer, 1, update.Coarse,
                coarseRegions[..update.Coarse.RegionCount]);

            TerrainDiagnostics.Gpu(
                $"CLIPMAP_DENSITY_UPDATE level=1 spacing=2m origin=({update.Coarse.OriginSampleX}," +
                $"{update.Coarse.OriginSampleY},{update.Coarse.OriginSampleZ}) ring=({update.Coarse.RingX}," +
                $"{update.Coarse.RingY},{update.Coarse.RingZ}) delta=({update.Coarse.DeltaCellsX}," +
                $"{update.Coarse.DeltaCellsY},{update.Coarse.DeltaCellsZ}) boxes={update.Coarse.RegionCount} " +
                $"samples={update.Coarse.UpdatedSamples} full={update.Coarse.FullRefresh}");
        }

        foreach (TerrainFastLodEdit edit in _pendingClipmapEdits)
        {
            DispatchClipmapEditToResidentLevel(commandBuffer, 0, update.Fine, edit);
            DispatchClipmapEditToResidentLevel(commandBuffer, 1, update.Coarse, edit);
            MarkDirtyPagesForEdit(update.Fine, 0, edit, dirtyPages);
            MarkDirtyPagesForEdit(update.Coarse, 8, edit, dirtyPages);
            _committedClipmapEdits.Add(edit);
        }

        Vector4 fineOriginSpacing = new(
            WorldOrigin.X + update.Fine.OriginSampleX,
            WorldOrigin.Y + update.Fine.OriginSampleY,
            WorldOrigin.Z + update.Fine.OriginSampleZ,
            update.Fine.SpacingMeters);
        Vector4 coarseOriginSpacing = new(
            WorldOrigin.X + update.Coarse.OriginSampleX,
            WorldOrigin.Y + update.Coarse.OriginSampleY,
            WorldOrigin.Z + update.Coarse.OriginSampleZ,
            update.Coarse.SpacingMeters);

        int rebuiltFine = 0;
        int rebuiltCoarse = 0;
        for (int blockId = 0; blockId < 8; blockId++)
        {
            if (dirtyPages[blockId])
            {
                _surfaceNets.RecordClipmapBuild(
                    commandBuffer, 0, blockId,
                    fineOriginSpacing,
                    update.Fine.RingX, update.Fine.RingY, update.Fine.RingZ);
                rebuiltFine++;
            }

            if (dirtyPages[8 + blockId])
            {
                _surfaceNets.RecordClipmapBuild(
                    commandBuffer, 1, blockId,
                    coarseOriginSpacing,
                    update.Coarse.RingX, update.Coarse.RingY, update.Coarse.RingZ);
                rebuiltCoarse++;
            }
        }

        if (rebuiltFine > 0 || rebuiltCoarse > 0)
            TerrainDiagnostics.Gpu(
                $"CLIPMAP_MESH_DIRTY fine={rebuiltFine}/8 coarse={rebuiltCoarse}/8 " +
                $"poolPages=16 buildReason=sample-or-edit-change");

        _pendingClipmapEdits.Clear();
    }

    private static UInt128 BuildAxisMask(int start, int length)
    {
        if (length >= TerrainClipmap3D.SamplesPerAxis)
            return (UInt128.One << TerrainClipmap3D.SamplesPerAxis) - 1;

        UInt128 mask = 0;
        for (int i = 0; i < length; i++)
            mask |= (UInt128)1 << (start + i);
        return mask;
    }

    private static int Mod64(int value) => (value % 64 + 64) % 64;

    private static UInt128 BuildPageSupportMask(int pageOffset, int ringOffset)
    {
        UInt128 mask = 0;
        for (int i = -2; i <= 34; i++)
        {
            int physical = Mod64(pageOffset + i);
            int logical = Mod64(physical - ringOffset);
            mask |= (UInt128)1 << physical;
            if (logical == 63)
                mask |= (UInt128)1 << TerrainClipmap3D.CellsPerAxis;
        }
        return mask;
    }

    private static void MarkDirtyPagesForRegion(
        in TerrainClipmapRegion region,
        in TerrainClipmapLevelUpdate state,
        int pageBase,
        Span<bool> dirtyPages)
    {
        UInt128 regionX = BuildAxisMask(region.TextureX, region.SizeX);
        UInt128 regionY = BuildAxisMask(region.TextureY, region.SizeY);
        UInt128 regionZ = BuildAxisMask(region.TextureZ, region.SizeZ);

        for (int block = 0; block < 8; block++)
        {
            int offsetX = (block & 1) * 32;
            int offsetY = ((block >> 1) & 1) * 32;
            int offsetZ = ((block >> 2) & 1) * 32;
            if ((regionX & BuildPageSupportMask(offsetX, state.RingX)) == 0 ||
                (regionY & BuildPageSupportMask(offsetY, state.RingY)) == 0 ||
                (regionZ & BuildPageSupportMask(offsetZ, state.RingZ)) == 0)
                continue;

            dirtyPages[pageBase + block] = true;
        }
    }

    private static void MarkDirtyPagesForEdit(
        in TerrainClipmapLevelUpdate state,
        int pageBase,
        in TerrainFastLodEdit edit,
        Span<bool> dirtyPages)
    {
        float expansion = edit.Mode == TerrainLodFastEditMode.Smooth
            ? state.SpacingMeters
            : 0f;
        float radius = edit.Stroke.RadiusMeters + expansion;
        float radiusSquared = radius * radius;
        int spacing = state.SpacingMeters;

        for (int block = 0; block < 8; block++)
        {
            int offsetX = (block & 1) * 32;
            int offsetY = ((block >> 1) & 1) * 32;
            int offsetZ = ((block >> 2) & 1) * 32;
            float minX = float.PositiveInfinity, minY = float.PositiveInfinity, minZ = float.PositiveInfinity;
            float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity, maxZ = float.NegativeInfinity;

            for (int i = -2; i <= 34; i++)
            {
                int logicalX = Mod64(Mod64(offsetX + i) - state.RingX);
                int logicalY = Mod64(Mod64(offsetY + i) - state.RingY);
                int logicalZ = Mod64(Mod64(offsetZ + i) - state.RingZ);
                float x = WorldOrigin.X + state.OriginSampleX + logicalX * spacing;
                float y = WorldOrigin.Y + state.OriginSampleY + logicalY * spacing;
                float z = WorldOrigin.Z + state.OriginSampleZ + logicalZ * spacing;
                minX = MathF.Min(minX, x); maxX = MathF.Max(maxX, x);
                minY = MathF.Min(minY, y); maxY = MathF.Max(maxY, y);
                minZ = MathF.Min(minZ, z); maxZ = MathF.Max(maxZ, z);
                if (logicalX == 63)
                    maxX = MathF.Max(maxX, WorldOrigin.X + state.OriginSampleX + 64f * spacing);
                if (logicalY == 63)
                    maxY = MathF.Max(maxY, WorldOrigin.Y + state.OriginSampleY + 64f * spacing);
                if (logicalZ == 63)
                    maxZ = MathF.Max(maxZ, WorldOrigin.Z + state.OriginSampleZ + 64f * spacing);
            }

            Vector3 minimum = new(minX, minY, minZ);
            Vector3 maximum = new(maxX, maxY, maxZ);
            Vector3 closest = Vector3.Clamp(edit.Stroke.Center, minimum, maximum);
            if (Vector3.DistanceSquared(closest, edit.Stroke.Center) <= radiusSquared)
                dirtyPages[pageBase + block] = true;
        }
    }

    private void DispatchClipmapEditToResidentLevel(
        CommandBuffer commandBuffer,
        int level,
        in TerrainClipmapLevelUpdate state,
        in TerrainFastLodEdit edit)
    {
        Span<TerrainClipmapRegion> regions =
            stackalloc TerrainClipmapRegion[TerrainClipmap3D.RegionCapacity];
        int count = TerrainClipmap3D.BuildFullRegions(state, regions);
        int spacing = state.SpacingMeters;

        if (edit.Mode == TerrainLodFastEditMode.Smooth)
        {
            int scratchSet = level == 0 ? 3 : 6;
            int copyBackSet = level == 0 ? 4 : 7;
            bool touched = false;
            foreach (TerrainClipmapRegion region in regions[..count])
            {
                if (!IntersectsClipmapRegion(region, spacing, edit))
                    continue;

                DispatchClipmapRegion(
                    commandBuffer, level, spacing, region,
                    state.RingX, state.RingY, state.RingZ,
                    (int)edit.Mode + 1, scratchSet, edit.Stroke);
                touched = true;
            }

            if (!touched)
                return;

            BarrierForCompute(commandBuffer, _clipmapScratchImages[level]);
            foreach (TerrainClipmapRegion region in regions[..count])
            {
                if (!IntersectsClipmapRegion(region, spacing, edit))
                    continue;

                DispatchClipmapRegion(
                    commandBuffer, level, spacing, region,
                    state.RingX, state.RingY, state.RingZ,
                    mode: 7, descriptorSet: copyBackSet, stroke: default);
            }
            BarrierForCompute(commandBuffer, _clipmapImages[level]);
            return;
        }

        foreach (TerrainClipmapRegion region in regions[..count])
        {
            if (!IntersectsClipmapRegion(region, spacing, edit))
                continue;

            ApplyClipmapEditToRegion(commandBuffer, level, state, region, edit);
        }
    }

    private void ReplayCommittedEditsIntoRegions(
        CommandBuffer commandBuffer,
        int level,
        in TerrainClipmapLevelUpdate state,
        ReadOnlySpan<TerrainClipmapRegion> regions)
    {
        int scratchSet = level == 0 ? 3 : 6;
        int copyBackSet = level == 0 ? 4 : 7;
        int spacingMeters = state.SpacingMeters;

        // Apply operations in commit order across all disjoint slabs. Smooth
        // reads neighboring cells, so every slab must finish its scratch pass
        // before any slab copies the result back to the canonical image.
        foreach (TerrainFastLodEdit edit in _committedClipmapEdits)
        {
            if (edit.Mode == TerrainLodFastEditMode.Smooth)
            {
                bool touched = false;
                foreach (TerrainClipmapRegion region in regions)
                {
                    if (!IntersectsClipmapRegion(region, spacingMeters, edit))
                        continue;

                    DispatchClipmapRegion(
                        commandBuffer, level, spacingMeters, region,
                        state.RingX, state.RingY, state.RingZ,
                        (int)edit.Mode + 1, scratchSet, edit.Stroke);
                    touched = true;
                }

                if (!touched)
                    continue;

                BarrierForCompute(commandBuffer, _clipmapScratchImages[level]);
                foreach (TerrainClipmapRegion region in regions)
                {
                    if (!IntersectsClipmapRegion(region, spacingMeters, edit))
                        continue;

                    DispatchClipmapRegion(
                        commandBuffer, level, spacingMeters, region,
                        state.RingX, state.RingY, state.RingZ,
                        mode: 7, descriptorSet: copyBackSet, stroke: default);
                }
                BarrierForCompute(commandBuffer, _clipmapImages[level]);
                continue;
            }

            foreach (TerrainClipmapRegion region in regions)
            {
                if (!IntersectsClipmapRegion(region, spacingMeters, edit))
                    continue;

                ApplyClipmapEditToRegion(
                    commandBuffer, level, state, region, edit);
            }
        }
    }

    private static bool IntersectsClipmapRegion(
        in TerrainClipmapRegion region,
        int spacingMeters,
        in TerrainFastLodEdit edit)
    {
        float expansion = edit.Mode == TerrainLodFastEditMode.Smooth
            ? spacingMeters
            : 0f;
        Vector3 minimum = new(
            WorldOrigin.X + region.WorldSampleX - expansion,
            WorldOrigin.Y + region.WorldSampleY - expansion,
            WorldOrigin.Z + region.WorldSampleZ - expansion);
        Vector3 maximum = minimum + new Vector3(
            Math.Max(0, region.SizeX - 1) * spacingMeters + expansion * 2f,
            Math.Max(0, region.SizeY - 1) * spacingMeters + expansion * 2f,
            Math.Max(0, region.SizeZ - 1) * spacingMeters + expansion * 2f);
        Vector3 closest = Vector3.Clamp(edit.Stroke.Center, minimum, maximum);
        return Vector3.DistanceSquared(closest, edit.Stroke.Center) <=
            edit.Stroke.RadiusMeters * edit.Stroke.RadiusMeters;
    }

    private void ApplyClipmapEditToRegion(
        CommandBuffer commandBuffer,
        int level,
        in TerrainClipmapLevelUpdate state,
        in TerrainClipmapRegion region,
        in TerrainFastLodEdit edit)
    {
        int canonicalSet = level == 0 ? 2 : 5;
        int scratchSet = level == 0 ? 3 : 6;
        int copyBackSet = level == 0 ? 4 : 7;
        int shaderMode = (int)edit.Mode + 1;
        int spacingMeters = state.SpacingMeters;

        if (edit.Mode == TerrainLodFastEditMode.Smooth)
        {
            DispatchClipmapRegion(
                commandBuffer, level, spacingMeters, region,
                state.RingX, state.RingY, state.RingZ,
                shaderMode, scratchSet, edit.Stroke);
            BarrierForCompute(commandBuffer, _clipmapScratchImages[level]);
            DispatchClipmapRegion(
                commandBuffer, level, spacingMeters, region,
                state.RingX, state.RingY, state.RingZ,
                mode: 7, descriptorSet: copyBackSet, stroke: default);
        }
        else
        {
            DispatchClipmapRegion(
                commandBuffer, level, spacingMeters, region,
                state.RingX, state.RingY, state.RingZ,
                shaderMode, canonicalSet, edit.Stroke);
        }

        BarrierForCompute(commandBuffer, _clipmapImages[level]);
    }

    private void DispatchClipmapRegion(
        CommandBuffer commandBuffer,
        int level,
        int spacingMeters,
        in TerrainClipmapRegion region,
        int ringX,
        int ringY,
        int ringZ,
        int mode,
        int descriptorSet,
        in TerrainBrushStroke stroke)
    {
        DensityPushConstants constants = new()
        {
            Mode = mode,
            SizeX = region.SizeX,
            SizeY = region.SizeY,
            SizeZ = region.SizeZ,
            SampleOriginStep = new Vector4(
                (float)(WorldOrigin.X + region.WorldSampleX),
                (float)(WorldOrigin.Y + region.WorldSampleY),
                (float)(WorldOrigin.Z + region.WorldSampleZ),
                spacingMeters),
            WorldOriginWidth = new Vector4(
                WorldOrigin.X, WorldOrigin.Y, WorldOrigin.Z, WorldWidth),
            WorldDepthHeight = new Vector4(WorldDepth, WorldHeight, 0f, 0f),
            BrushCenterRadius = new Vector4(
                stroke.Center.X, stroke.Center.Y, stroke.Center.Z, stroke.RadiusMeters),
            BrushStrength = new Vector4(stroke.Strength, 0f, 0f, 0f),
            DestinationOffsetX = region.TextureX,
            DestinationOffsetY = region.TextureY,
            DestinationOffsetZ = region.TextureZ,
            DestinationOffsetPadding = 0,
            ClipmapRingX = ringX,
            ClipmapRingY = ringY,
            ClipmapRingZ = ringZ,
            ClipmapRingFlags = 1
        };

        commandBuffer.BindPipeline(VkPipelineBindPoint.Compute, _computePipeline);
        commandBuffer.BindDescriptorSets(
            VkPipelineBindPoint.Compute,
            _pipelineLayout,
            0,
            [_descriptorSets[descriptorSet]],
            []);
        commandBuffer.PushConstants(
            _pipelineLayout,
            VkShaderStageFlags.ComputeBit,
            0,
            MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in constants, 1)));
        commandBuffer.Dispatch(
            (region.SizeX + LocalSize - 1) / LocalSize,
            (region.SizeY + LocalSize - 1) / LocalSize,
            (region.SizeZ + LocalSize - 1) / LocalSize);
    }

    public void QueueRemoveSurfaceBlock(int blockId) =>
        _surfaceNets.QueueRemoveBlock(blockId);

    public void MarkBrushReadbackSubmitted(long frameSerial)
    {
        if (!_brushReadbackNeedsSubmit)
            return;

        _brushReadbackSerial = frameSerial;
        _brushReadbackNeedsSubmit = false;
    }

    public void CompleteBrushReadback(long completedFrameSerial)
    {
        if (!_brushReadbackPending ||
            _brushReadbackSerial <= 0 ||
            completedFrameSerial < _brushReadbackSerial ||
            _baselineDensity is null)
            return;

        VkResult invalidate = _allocator.InvalidateAllocation(
            _readbackAllocation,
            ByteSize.Zero,
            ByteSize.Of(ReadbackBytes));
        if (invalidate != VkResult.Success)
            throw new InvalidOperationException(
                $"GPU density brush readback invalidation failed: {invalidate}.");

        float* active = _readbackMapped + _activeImage * VoxelCount;
        int changed = 0;
        float maximumDelta = 0f;
        for (int i = 0; i < VoxelCount; i++)
        {
            float delta = MathF.Abs(active[i] - _baselineDensity[i]);
            if (delta <= 0.5f / TerrainGrid.DensityQuantization)
                continue;

            changed++;
            maximumDelta = MathF.Max(maximumDelta, delta);
        }

        TerrainDiagnostics.Gpu(
            $"DENSITY_GPU_BRUSH_READBACK status={(changed > 0 ? "PASS" : "NO_CHANGE")} " +
            $"serial={_brushReadbackSerial} activeImage={_activeImage} " +
            $"changedVoxelsVsBase={changed} maxDelta={maximumDelta:0.######}");

        _brushReadbackPending = false;
        _brushReadbackNeedsSubmit = false;
        _brushReadbackSerial = 0;
    }

    private void RecordInitialGeneration(CommandBuffer commandBuffer)
    {
        BeginReadbackBufferWrite(commandBuffer);

        // Capture the real 1 m / 2 m clipmap images, not only the legacy
        // diagnostic brick. Their ring origins are retained for address reconstruction.
        CopyImageToReadback(
            commandBuffer, _clipmapImages[0],
            ClipmapFineReadbackOffset, ClipmapVolumeSize);
        CopyImageToReadback(
            commandBuffer, _clipmapImages[1],
            ClipmapCoarseReadbackOffset, ClipmapVolumeSize);

        VkImageMemoryBarrier barrierA = CreateImageBarrier(
            _images[0],
            VkImageLayout.Undefined,
            VkImageLayout.General,
            VkAccessFlags.None,
            VkAccessFlags.ShaderWriteBit);
        VkImageMemoryBarrier barrierB = CreateImageBarrier(
            _images[1],
            VkImageLayout.Undefined,
            VkImageLayout.General,
            VkAccessFlags.None,
            VkAccessFlags.ShaderWriteBit);

        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.TopOfPipeBit,
            VkPipelineStageFlags.ComputeShaderBit,
            VkDependencyFlags.None,
            [],
            [],
            [barrierA, barrierB]);

        // Base SDF generation and direct readback establish the storage-image write path.
        Dispatch(commandBuffer, 0, 0, FirstSampleOrigin, default);
        BarrierForCompute(commandBuffer, _images[0]);
        CopyImageToReadback(
            commandBuffer, _images[0],
            ReadbackOffset(BaseReadbackSlot), VolumeSize);

        TerrainBrushStroke validationStroke = new(
            ValidationBrushCenter,
            ValidationBrushRadius,
            ValidationBrushStrength,
            1);

        // Read back the raised image before applying Lower. This prevents a
        // raise/lower round trip from hiding a broken write path.
        Dispatch(
            commandBuffer,
            descriptorSetIndex: 1,
            mode: (int)TerrainLodFastEditMode.Raise + 1,
            FirstSampleOrigin,
            validationStroke);
        CopyImageToReadback(
            commandBuffer, _images[1],
            ReadbackOffset(RaiseOnlyReadbackSlot), VolumeSize);

        Dispatch(
            commandBuffer,
            descriptorSetIndex: 0,
            mode: (int)TerrainLodFastEditMode.Lower + 1,
            FirstSampleOrigin,
            validationStroke);
        CopyImageToReadback(
            commandBuffer, _images[0],
            ReadbackOffset(RaiseLowerReadbackSlot), VolumeSize);

        // The same deterministic world-space field is regenerated in volumes
        // shifted along X, Y and Z. Their shared samples must match bit-for-bit.
        Dispatch(commandBuffer, 1, 0, OverlapSampleOriginX, default);
        CopyImageToReadback(
            commandBuffer, _images[1],
            ReadbackOffset(OverlapXReadbackSlot), VolumeSize);

        Dispatch(commandBuffer, 1, 0, OverlapSampleOriginY, default);
        CopyImageToReadback(
            commandBuffer, _images[1],
            ReadbackOffset(OverlapYReadbackSlot), VolumeSize);

        Dispatch(commandBuffer, 1, 0, OverlapSampleOriginZ, default);
        CopyImageToReadback(
            commandBuffer, _images[1],
            ReadbackOffset(OverlapZReadbackSlot), VolumeSize);

        // Restore the persistent fixed work image; validation snapshots stay in
        // the readback buffer until the first frame fence completes.
        Dispatch(commandBuffer, 0, 0, FirstSampleOrigin, default);
        BarrierForCompute(commandBuffer, _images[0]);
        _activeImage = 0;

        FinishReadbackBufferWrite(commandBuffer);
        _validationPending = true;

        TerrainDiagnostics.Gpu(
            $"DENSITY_GPU_DISPATCH volume={VolumeSize}^3 groups={VolumeSize / LocalSize}^3 " +
            $"sampleOrigin={FirstSampleOrigin} brushCenter={ValidationBrushCenter} " +
            $"overlapAxes=xyz clipmapSamples={ClipmapVolumeSize}^3x2 " +
            "passes=base-readback,raise-readback,lower-readback,overlap-x,overlap-y,overlap-z,clipmap-readback");
    }

    private void RecordBrush(CommandBuffer commandBuffer, in TerrainFastLodEdit edit)
    {
        int destinationSet = _activeImage == 0 ? 1 : 0;
        int shaderMode = (int)edit.Mode + 1;

        Dispatch(
            commandBuffer,
            destinationSet,
            shaderMode,
            FirstSampleOrigin,
            edit.Stroke);

        BarrierAllForCompute(commandBuffer);
        _activeImage = 1 - _activeImage;

        TerrainDiagnostics.Gpu(
            $"DENSITY_GPU_BRUSH id={edit.Id} mode={edit.Mode} sourceVersion={edit.CommittedSourceVersion} " +
            $"activeImage={_activeImage} center={edit.Stroke.Center} radius={edit.Stroke.RadiusMeters:0.###} " +
            $"strength={edit.Stroke.Strength:0.###}");
    }

    private bool IntersectsWorkVolume(
        in TerrainBrushStroke stroke,
        TerrainLodFastEditMode mode)
    {
        Vector3 minimum = FirstSampleOrigin;
        Vector3 maximum = FirstSampleOrigin +
            new Vector3(VolumeSize - 1) * DensitySpacing;

        if (mode == TerrainLodFastEditMode.Smooth)
        {
            Vector3 innerMinimum = minimum + new Vector3(DensitySpacing);
            Vector3 innerMaximum = maximum - new Vector3(DensitySpacing);
            return stroke.Center.X - stroke.RadiusMeters >= innerMinimum.X &&
                   stroke.Center.Y - stroke.RadiusMeters >= innerMinimum.Y &&
                   stroke.Center.Z - stroke.RadiusMeters >= innerMinimum.Z &&
                   stroke.Center.X + stroke.RadiusMeters <= innerMaximum.X &&
                   stroke.Center.Y + stroke.RadiusMeters <= innerMaximum.Y &&
                   stroke.Center.Z + stroke.RadiusMeters <= innerMaximum.Z;
        }

        Vector3 closest = Vector3.Clamp(stroke.Center, minimum, maximum);
        return Vector3.DistanceSquared(closest, stroke.Center) <=
            stroke.RadiusMeters * stroke.RadiusMeters;
    }

    private void Dispatch(
        CommandBuffer commandBuffer,
        int descriptorSetIndex,
        int mode,
        Vector3 sampleOrigin,
        in TerrainBrushStroke stroke)
    {
        DensityPushConstants constants = new()
        {
            Mode = mode,
            SizeX = VolumeSize,
            SizeY = VolumeSize,
            SizeZ = VolumeSize,
            SampleOriginStep = new Vector4(
                sampleOrigin.X, sampleOrigin.Y, sampleOrigin.Z, DensitySpacing),
            WorldOriginWidth = new Vector4(
                WorldOrigin.X, WorldOrigin.Y, WorldOrigin.Z, WorldWidth),
            WorldDepthHeight = new Vector4(WorldDepth, WorldHeight, 0f, 0f),
            BrushCenterRadius = new Vector4(
                stroke.Center.X, stroke.Center.Y, stroke.Center.Z, stroke.RadiusMeters),
            BrushStrength = new Vector4(stroke.Strength, 0f, 0f, 0f),
            DestinationOffsetX = 0,
            DestinationOffsetY = 0,
            DestinationOffsetZ = 0
        };

        commandBuffer.BindPipeline(VkPipelineBindPoint.Compute, _computePipeline);
        commandBuffer.BindDescriptorSets(
            VkPipelineBindPoint.Compute,
            _pipelineLayout,
            0,
            [_descriptorSets[descriptorSetIndex]],
            []);
        commandBuffer.PushConstants(
            _pipelineLayout,
            VkShaderStageFlags.ComputeBit,
            0,
            MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in constants, 1)));
        commandBuffer.Dispatch(
            VolumeSize / LocalSize,
            VolumeSize / LocalSize,
            VolumeSize / LocalSize);
    }

    private void BarrierForCompute(CommandBuffer commandBuffer, VkImage image)
    {
        VkImageMemoryBarrier barrier = CreateImageBarrier(
            image,
            VkImageLayout.General,
            VkImageLayout.General,
            VkAccessFlags.ShaderWriteBit,
            VkAccessFlags.ShaderReadBit | VkAccessFlags.ShaderWriteBit);

        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.ComputeShaderBit,
            VkPipelineStageFlags.ComputeShaderBit,
            VkDependencyFlags.None,
            [],
            [],
            [barrier]);
    }

    private void BarrierAllForCompute(CommandBuffer commandBuffer)
    {
        VkImageMemoryBarrier barrierA = CreateImageBarrier(
            _images[0],
            VkImageLayout.General,
            VkImageLayout.General,
            VkAccessFlags.ShaderReadBit | VkAccessFlags.ShaderWriteBit,
            VkAccessFlags.ShaderReadBit | VkAccessFlags.ShaderWriteBit);
        VkImageMemoryBarrier barrierB = CreateImageBarrier(
            _images[1],
            VkImageLayout.General,
            VkImageLayout.General,
            VkAccessFlags.ShaderReadBit | VkAccessFlags.ShaderWriteBit,
            VkAccessFlags.ShaderReadBit | VkAccessFlags.ShaderWriteBit);

        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.ComputeShaderBit,
            VkPipelineStageFlags.ComputeShaderBit,
            VkDependencyFlags.None,
            [],
            [],
            [barrierA, barrierB]);
    }

    private void BeginReadbackBufferWrite(CommandBuffer commandBuffer)
    {
        VkBufferMemoryBarrier reuseReadbackBuffer = new()
        {
            SrcAccessMask = VkAccessFlags.HostReadBit | VkAccessFlags.TransferWriteBit,
            DstAccessMask = VkAccessFlags.TransferWriteBit,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Buffer = _readbackBuffer,
            Offset = ByteSize.Zero,
            Size = ByteSize.Of(ReadbackBytes)
        };

        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.HostBit | VkPipelineStageFlags.TransferBit,
            VkPipelineStageFlags.TransferBit,
            VkDependencyFlags.None,
            [],
            [reuseReadbackBuffer],
            []);
    }

    private void CopyImageToReadback(
        CommandBuffer commandBuffer,
        VkImage image,
        int offsetBytes,
        int imageSize)
    {
        VkImageMemoryBarrier toTransfer = CreateImageBarrier(
            image,
            VkImageLayout.General,
            VkImageLayout.TransferSrcOptimal,
            VkAccessFlags.ShaderReadBit | VkAccessFlags.ShaderWriteBit,
            VkAccessFlags.TransferReadBit);

        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.ComputeShaderBit,
            VkPipelineStageFlags.TransferBit,
            VkDependencyFlags.None,
            [],
            [],
            [toTransfer]);

        commandBuffer.CopyImageToBuffer(
            image,
            VkImageLayout.TransferSrcOptimal,
            _readbackBuffer,
            [CreateCopyRegion(ByteSize.Of(offsetBytes), imageSize)]);

        VkImageMemoryBarrier restore = CreateImageBarrier(
            image,
            VkImageLayout.TransferSrcOptimal,
            VkImageLayout.General,
            VkAccessFlags.TransferReadBit,
            VkAccessFlags.ShaderReadBit | VkAccessFlags.ShaderWriteBit);

        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.TransferBit,
            VkPipelineStageFlags.ComputeShaderBit,
            VkDependencyFlags.None,
            [],
            [],
            [restore]);
    }

    private void FinishReadbackBufferWrite(CommandBuffer commandBuffer)
    {
        VkMemoryBarrier hostReadBarrier = new()
        {
            SrcAccessMask = VkAccessFlags.TransferWriteBit,
            DstAccessMask = VkAccessFlags.HostReadBit
        };

        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.TransferBit,
            VkPipelineStageFlags.HostBit,
            VkDependencyFlags.None,
            [hostReadBarrier],
            [],
            []);
    }

    private void RecordReadback(CommandBuffer commandBuffer)
    {
        BeginReadbackBufferWrite(commandBuffer);
        CopyImageToReadback(
            commandBuffer, _images[0],
            ReadbackOffset(0), VolumeSize);
        CopyImageToReadback(
            commandBuffer, _images[1],
            ReadbackOffset(1), VolumeSize);
        FinishReadbackBufferWrite(commandBuffer);
    }

    private static int ReadbackOffset(int slot) =>
        checked(slot * VoxelCount * sizeof(float));

    private static VkBufferImageCopy CreateCopyRegion(ByteSize offset, int imageSize) => new()
    {
        BufferOffset = offset,
        ImageSubresource = new VkImageSubresourceLayers
        {
            AspectMask = VkImageAspectFlags.ColorBit,
            MipLevel = 0,
            BaseArrayLayer = 0,
            LayerCount = 1
        },
        ImageOffset = new VkOffset3D { X = 0, Y = 0, Z = 0 },
        ImageExtent = new VkExtent3D
        {
            Width = imageSize,
            Height = imageSize,
            Depth = imageSize
        }
    };

    private static VkImageMemoryBarrier CreateImageBarrier(
        VkImage image,
        VkImageLayout oldLayout,
        VkImageLayout newLayout,
        VkAccessFlags sourceAccess,
        VkAccessFlags destinationAccess) => new()
    {
        SrcAccessMask = sourceAccess,
        DstAccessMask = destinationAccess,
        OldLayout = oldLayout,
        NewLayout = newLayout,
        SrcQueueFamilyIndex = -1,
        DstQueueFamilyIndex = -1,
        Image = image,
        SubresourceRange = new VkImageSubresourceRange
        {
            AspectMask = VkImageAspectFlags.ColorBit,
            BaseMipLevel = 0,
            LevelCount = 1,
            BaseArrayLayer = 0,
            LayerCount = 1
        }
    };

    public void MarkValidationSubmitted(long frameSerial)
    {
        if (_validationPending && _validationFrameSerial == 0)
            _validationFrameSerial = frameSerial;
    }

    public void CompleteValidation(long completedFrameSerial)
    {
        if (!_validationPending)
            return;

        if (_validationTask is Task validationTask)
        {
            if (!validationTask.IsCompleted)
                return;

            validationTask.GetAwaiter().GetResult();
            _validationTask = null;
            _validationPending = false;
            _validationFrameSerial = 0;
            return;
        }

        if (_validationCompleted ||
            _validationFrameSerial <= 0 ||
            completedFrameSerial < _validationFrameSerial)
            return;

        VkResult invalidate = _allocator.InvalidateAllocation(
            _readbackAllocation,
            ByteSize.Zero,
            ByteSize.Of(ReadbackBytes));
        if (invalidate != VkResult.Success)
            throw new InvalidOperationException(
                $"GPU density readback invalidation failed: {invalidate}.");

        // The mapped readback allocation remains immutable until this task
        // completes. Record() is gated while validation is pending, so no
        // later command can overwrite the buffer or move the captured clipmap.
        _validationTask = Task.Run(CompleteValidationCpu);
        TerrainDiagnostics.Gpu("DENSITY_GPU_VALIDATION_QUEUED asyncCpuReference=true");
    }

    private void CompleteValidationCpu()
    {
        float* baseDensity = _readbackMapped + BaseReadbackSlot * VoxelCount;
        float* overlapX = _readbackMapped + OverlapXReadbackSlot * VoxelCount;
        float* overlapY = _readbackMapped + OverlapYReadbackSlot * VoxelCount;
        float* overlapZ = _readbackMapped + OverlapZReadbackSlot * VoxelCount;
        float* raisedDensity = _readbackMapped + RaiseOnlyReadbackSlot * VoxelCount;
        float* roundTripDensity = _readbackMapped + RaiseLowerReadbackSlot * VoxelCount;
        float* fineDensity = _readbackMapped + ClipmapFineReadbackOffset / sizeof(float);
        float* coarseDensity = _readbackMapped + ClipmapCoarseReadbackOffset / sizeof(float);

        _baselineDensity = new float[VoxelCount];
        int compared = 0;
        int baseMismatches = 0;
        float maximumBaseError = 0f;
        int noiseSamples = 0;
        int noiseMismatches = 0;

        int brushSamples = 0;
        int raisedChangedSamples = 0;
        int raiseMismatches = 0;
        int roundTripMismatches = 0;
        float maximumRaiseError = 0f;
        float maximumRoundTripError = 0f;

        // Compare every sample in the 64^3 brick with the authoritative CPU field.
        // CPU evaluation is startup-only; runtime density generation remains in Compute.
        for (int z = 0; z < VolumeSize; z++)
        for (int y = 0; y < VolumeSize; y++)
        for (int x = 0; x < VolumeSize; x++)
        {
            int index = x + y * VolumeSize + z * VolumeSize * VolumeSize;
            Vector3 position = FirstSampleOrigin +
                new Vector3(x, y, z) * DensitySpacing;
            float expectedBase = TerrainDensitySource.GetDensity(
                position, WorldOrigin, WorldWidth, WorldDepth);
            _baselineDensity[index] = expectedBase;

            float actualBase = baseDensity[index];
            float baseError = MathF.Abs(actualBase - expectedBase);
            maximumBaseError = MathF.Max(maximumBaseError, baseError);
            if (!float.IsFinite(actualBase) ||
                !float.IsFinite(expectedBase) ||
                baseError > DensityValidationTolerance)
                baseMismatches++;
            compared++;

            // Explicitly require the branch which adds surface noise to execute
            // in this brick, away from cave and cliff overrides.
            Vector3 local = position - WorldOrigin;
            float unnoised = TerrainLandform.EvaluateBaseSolidDistance(
                local.X, local.Y, local.Z, WorldWidth, WorldDepth);
            float cave = TerrainCaveField.Sample(
                local, WorldWidth * 0.5f, WorldDepth * 0.5f);
            float cliffX = local.X - WorldWidth * 0.5f;
            float cliffZ = local.Z - WorldDepth * 0.5f;
            bool insideCliff =
                MathF.Abs(cliffX) < 62f && MathF.Abs(cliffZ) < 10f &&
                local.Y > 0f && local.Y < 99f;
            if (!insideCliff && cave <= 0f && MathF.Abs(unnoised) < 0.65f)
            {
                float noiseContribution = TerrainNoise.PerlinNoise(
                    position.X * 0.8f, position.Z * 0.8f, 1207) * 0.12f;
                if (MathF.Abs(noiseContribution) > 0.005f)
                {
                    noiseSamples++;
                    float expectedNoisy = unnoised + noiseContribution;
                    if (MathF.Abs(actualBase - expectedNoisy) > DensityValidationTolerance ||
                        MathF.Abs(actualBase - unnoised) < MathF.Abs(noiseContribution) * 0.5f)
                        noiseMismatches++;
                }
            }

            float distanceSquared = Vector3.DistanceSquared(
                position, ValidationBrushCenter);
            if (distanceSquared <= ValidationBrushRadius * ValidationBrushRadius)
            {
                float distance = MathF.Sqrt(distanceSquared);
                float t = distance / ValidationBrushRadius;
                float inverse = 1f - t;
                float falloff = inverse * inverse * (1f + 2f * t);

                float expectedRaised = ApplyValidationBrush(
                    expectedBase, ValidationBrushStrength * falloff, raise: true);
                float expectedRoundTrip = ApplyValidationBrush(
                    expectedRaised, ValidationBrushStrength * falloff, raise: false);

                float actualRaised = raisedDensity[index];
                float actualRoundTrip = roundTripDensity[index];
                float raiseError = MathF.Abs(actualRaised - expectedRaised);
                float roundTripError = MathF.Abs(actualRoundTrip - expectedRoundTrip);
                maximumRaiseError = MathF.Max(maximumRaiseError, raiseError);
                maximumRoundTripError = MathF.Max(maximumRoundTripError, roundTripError);

                if (!float.IsFinite(actualRaised) ||
                    raiseError > DensityValidationTolerance)
                    raiseMismatches++;
                if (!float.IsFinite(actualRoundTrip) ||
                    roundTripError > DensityValidationTolerance)
                    roundTripMismatches++;
                if (MathF.Abs(actualRaised - actualBase) > 0.5f / TerrainGrid.DensityQuantization)
                    raisedChangedSamples++;

                brushSamples++;
            }
        }

        // Three full half-volume overlap slabs catch axis-specific origin/offset mistakes.
        int boundarySamples = 0;
        int boundaryMismatches = 0;
        int boundaryExactMismatches = 0;
        int boundaryXMismatches = 0;
        int boundaryYMismatches = 0;
        int boundaryZMismatches = 0;
        float maximumBoundaryError = 0f;
        float maximumBoundaryErrorX = 0f;
        float maximumBoundaryErrorY = 0f;
        float maximumBoundaryErrorZ = 0f;
        for (int z = 0; z < VolumeSize; z++)
        for (int y = 0; y < VolumeSize; y++)
        for (int i = 0; i < VolumeSize / 2; i++)
        {
            int baseX = (i + VolumeSize / 2) + y * VolumeSize + z * VolumeSize * VolumeSize;
            int baseY = i + (y + VolumeSize / 2) * VolumeSize + z * VolumeSize * VolumeSize;
            int baseZ = i + y * VolumeSize + (z + VolumeSize / 2) * VolumeSize * VolumeSize;
            int overlapIndex = i + y * VolumeSize + z * VolumeSize * VolumeSize;

            float baseValueX = baseDensity[baseX];
            float overlapValueX = overlapX[overlapIndex];
            float errorX = MathF.Abs(baseValueX - overlapValueX);
            maximumBoundaryErrorX = MathF.Max(maximumBoundaryErrorX, errorX);
            maximumBoundaryError = MathF.Max(maximumBoundaryError, errorX);
            if (BitConverter.SingleToInt32Bits(baseValueX) !=
                BitConverter.SingleToInt32Bits(overlapValueX))
                boundaryExactMismatches++;
            if (!float.IsFinite(errorX) || errorX > DensityValidationTolerance)
            {
                boundaryMismatches++;
                boundaryXMismatches++;
            }

            float baseValueY = baseDensity[baseY];
            float overlapValueY = overlapY[overlapIndex];
            float errorY = MathF.Abs(baseValueY - overlapValueY);
            maximumBoundaryErrorY = MathF.Max(maximumBoundaryErrorY, errorY);
            maximumBoundaryError = MathF.Max(maximumBoundaryError, errorY);
            if (BitConverter.SingleToInt32Bits(baseValueY) !=
                BitConverter.SingleToInt32Bits(overlapValueY))
                boundaryExactMismatches++;
            if (!float.IsFinite(errorY) || errorY > DensityValidationTolerance)
            {
                boundaryMismatches++;
                boundaryYMismatches++;
            }

            float baseValueZ = baseDensity[baseZ];
            float overlapValueZ = overlapZ[overlapIndex];
            float errorZ = MathF.Abs(baseValueZ - overlapValueZ);
            maximumBoundaryErrorZ = MathF.Max(maximumBoundaryErrorZ, errorZ);
            maximumBoundaryError = MathF.Max(maximumBoundaryError, errorZ);
            if (BitConverter.SingleToInt32Bits(baseValueZ) !=
                BitConverter.SingleToInt32Bits(overlapValueZ))
                boundaryExactMismatches++;
            if (!float.IsFinite(errorZ) || errorZ > DensityValidationTolerance)
            {
                boundaryMismatches++;
                boundaryZMismatches++;
            }
            boundarySamples += 3;
        }

        // Probe known lower, middle and upper cave interiors.
        int caveProbes = 0;
        int caveMismatches = 0;
        ReadOnlySpan<Vector3> cavePoints =
        [
            new Vector3(0f, 40f, 0f),
            new Vector3(0f, 63f, 0f),
            new Vector3(0f, 76f, 0f)
        ];
        foreach (Vector3 cavePoint in cavePoints)
        {
            int x = (int)MathF.Round((cavePoint.X - FirstSampleOrigin.X) / DensitySpacing);
            int y = (int)MathF.Round((cavePoint.Y - FirstSampleOrigin.Y) / DensitySpacing);
            int z = (int)MathF.Round((cavePoint.Z - FirstSampleOrigin.Z) / DensitySpacing);
            int index = x + y * VolumeSize + z * VolumeSize * VolumeSize;
            Vector3 local = cavePoint - WorldOrigin;
            float caveInterior = TerrainCaveField.Sample(
                local, WorldWidth * 0.5f, WorldDepth * 0.5f);
            float expected = TerrainDensitySource.GetDensity(
                cavePoint, WorldOrigin, WorldWidth, WorldDepth);
            float actual = baseDensity[index];
            if (caveInterior <= 0f ||
                expected >= 0f ||
                actual >= 0f ||
                MathF.Abs(actual - expected) > DensityValidationTolerance)
                caveMismatches++;
            caveProbes++;
        }

        // Validate the actual clipmap storage images against the CPU reference,
        // then compare every shared 2 m lattice value bit-for-bit.
        int clipmapSamples = 0;
        int clipmapMismatches = 0;
        float maximumClipmapError = 0f;
        int crossLevelSamples = 0;
        int crossLevelMismatches = 0;

        ValidateClipmapSamples(
            fineDensity,
            TerrainClipmap3D.FineSpacingMeters,
            ref clipmapSamples,
            ref clipmapMismatches,
            ref maximumClipmapError);
        ValidateClipmapSamples(
            coarseDensity,
            TerrainClipmap3D.CoarseSpacingMeters,
            ref clipmapSamples,
            ref clipmapMismatches,
            ref maximumClipmapError);
        ValidateClipmapSharedLattice(
            fineDensity, coarseDensity,
            ref crossLevelSamples, ref crossLevelMismatches);

        bool clipmapLayoutValid =
            _clipmapValidationCaptured &&
            _validationFineLevel.FullRefresh &&
            _validationCoarseLevel.FullRefresh &&
            _validationFineLevel.SpacingMeters == TerrainClipmap3D.FineSpacingMeters &&
            _validationCoarseLevel.SpacingMeters == TerrainClipmap3D.CoarseSpacingMeters &&
            _validationFineLevel.RegionCount > 0 &&
            _validationCoarseLevel.RegionCount > 0;

        bool passed =
            clipmapLayoutValid &&
            compared == VoxelCount &&
            baseMismatches == 0 &&
            noiseSamples > 0 &&
            noiseMismatches == 0 &&
            brushSamples > 0 &&
            raisedChangedSamples > 0 &&
            raiseMismatches == 0 &&
            roundTripMismatches == 0 &&
            boundarySamples == 3 * (VolumeSize / 2) * VolumeSize * VolumeSize &&
            boundaryMismatches == 0 &&
            caveProbes == 3 &&
            caveMismatches == 0 &&
            clipmapSamples > 0 &&
            clipmapMismatches == 0 &&
            crossLevelSamples > 0 &&
            crossLevelMismatches == 0;

        _validationCompleted = true;
        _validationPassed = passed;

        TerrainDiagnostics.Gpu(
            $"DENSITY_GPU_VALIDATION status={(passed ? "PASS" : "FAIL")} " +
            $"readWriteSamples={compared} baseMismatches={baseMismatches} maxBaseError={maximumBaseError:0.######} " +
            $"noiseSamples={noiseSamples} noiseMismatches={noiseMismatches} " +
            $"caveProbes={caveProbes} caveMismatches={caveMismatches} " +
            $"brushSamples={brushSamples} raiseChanged={raisedChangedSamples} " +
            $"raiseMismatches={raiseMismatches} roundTripMismatches={roundTripMismatches} " +
            $"maxRaiseError={maximumRaiseError:0.######} maxRoundTripError={maximumRoundTripError:0.######} " +
            $"boundaryAxes=xyz boundarySamples={boundarySamples} boundaryMismatches={boundaryMismatches} " +
            $"boundaryExactMismatches={boundaryExactMismatches} maxBoundaryError={maximumBoundaryError:0.######} " +
            $"boundaryX={boundaryXMismatches}/131072 maxX={maximumBoundaryErrorX:0.######} " +
            $"boundaryY={boundaryYMismatches}/131072 maxY={maximumBoundaryErrorY:0.######} " +
            $"boundaryZ={boundaryZMismatches}/131072 maxZ={maximumBoundaryErrorZ:0.######} " +
            $"clipmapLayoutValid={clipmapLayoutValid} " +
            $"fineOrigin=({_validationFineLevel.OriginSampleX},{_validationFineLevel.OriginSampleY},{_validationFineLevel.OriginSampleZ}) " +
            $"coarseOrigin=({_validationCoarseLevel.OriginSampleX},{_validationCoarseLevel.OriginSampleY},{_validationCoarseLevel.OriginSampleZ}) " +
            $"clipmapSamples={clipmapSamples}/{2 * ClipmapVoxelCount} " +
            $"clipmapMismatches={clipmapMismatches} maxClipmapError={maximumClipmapError:0.######} " +
            $"crossLevelSamples={crossLevelSamples} crossLevelMismatches={crossLevelMismatches}");

        if (!passed)
            TerrainDiagnostics.Gpu(
                "DENSITY_GPU_NOT_READY reason=startup-validation-failed surfaceNetsDraw=disabled");
    }

    private static float ApplyValidationBrush(float density, float amount, bool raise)
    {
        float modified = raise ? density + amount : density - amount;
        float encoded = QuantizeDensity(modified);
        return encoded != QuantizeDensity(density) ? encoded : density;
    }

    private void ValidateClipmapSamples(
        float* values,
        int spacingMeters,
        ref int compared,
        ref int mismatches,
        ref float maximumError)
    {
        for (int z = 0; z < ClipmapVolumeSize; z++)
        for (int y = 0; y < ClipmapVolumeSize; y++)
        for (int x = 0; x < ClipmapVolumeSize; x++)
        {
            Vector3 worldPosition = _clipmap.GetWorldPositionAtTexture(
                spacingMeters, x, y, z);
            float expected = TerrainDensitySource.GetDensity(
                worldPosition, WorldOrigin, WorldWidth, WorldDepth);
            float actual = values[x + y * ClipmapVolumeSize + z * ClipmapVolumeSize * ClipmapVolumeSize];
            float error = MathF.Abs(actual - expected);
            maximumError = MathF.Max(maximumError, error);
            if (!float.IsFinite(actual) ||
                !float.IsFinite(expected) ||
                error > DensityValidationTolerance)
                mismatches++;
            compared++;
        }
    }

    private void ValidateClipmapSharedLattice(
        float* fine,
        float* coarse,
        ref int compared,
        ref int mismatches)
    {
        for (int z = 0; z < ClipmapVolumeSize; z++)
        for (int y = 0; y < ClipmapVolumeSize; y++)
        for (int x = 0; x < ClipmapVolumeSize; x++)
        {
            Vector3 worldPosition = _clipmap.GetWorldPositionAtTexture(
                TerrainClipmap3D.FineSpacingMeters, x, y, z);
            long sampleX = (long)MathF.Round(worldPosition.X - WorldOrigin.X);
            long sampleY = (long)MathF.Round(worldPosition.Y - WorldOrigin.Y);
            long sampleZ = (long)MathF.Round(worldPosition.Z - WorldOrigin.Z);

            if ((sampleX & 1L) != 0L ||
                (sampleY & 1L) != 0L ||
                (sampleZ & 1L) != 0L ||
                !_clipmap.TryMapWorldSampleToTexture(
                    TerrainClipmap3D.CoarseSpacingMeters,
                    sampleX, sampleY, sampleZ,
                    out int coarseX, out int coarseY, out int coarseZ))
                continue;

            int fineIndex = x + y * ClipmapVolumeSize + z * ClipmapVolumeSize * ClipmapVolumeSize;
            int coarseIndex = coarseX + coarseY * ClipmapVolumeSize +
                coarseZ * ClipmapVolumeSize * ClipmapVolumeSize;
            if (BitConverter.SingleToInt32Bits(fine[fineIndex]) !=
                BitConverter.SingleToInt32Bits(coarse[coarseIndex]))
                mismatches++;
            compared++;
        }
    }

    private static float QuantizeDensity(float value) =>
        Math.Clamp(MathF.Round(value * TerrainGrid.DensityQuantization, MidpointRounding.ToEven),
            short.MinValue, short.MaxValue) / TerrainGrid.DensityQuantization;

    public void Dispose()
    {
        if (_disposed)
            return;

        _device.WaitIdle();
        _validationTask?.GetAwaiter().GetResult();
        _validationTask = null;
        _surfaceNets.Dispose();

        if (!_readbackBuffer.IsNull())
            _allocator.DestroyBuffer(_readbackBuffer, _readbackAllocation);

        if (!_computePipeline.IsNull())
            _device.DestroyPipeline(_computePipeline, null);
        if (!_pipelineLayout.IsNull())
            _device.DestroyPipelineLayout(_pipelineLayout, null);
        if (!_descriptorPool.IsNull())
            _device.DestroyDescriptorPool(_descriptorPool, null);
        if (!_descriptorSetLayout.IsNull())
            _device.DestroyDescriptorSetLayout(_descriptorSetLayout, null);

        for (int i = 0; i < 2; i++)
        {
            if (!_views[i].IsNull())
                _device.DestroyImageView(_views[i], null);
            if (!_images[i].IsNull())
                _allocator.DestroyImage(_images[i], _imageAllocations[i]);
            if (!_clipmapViews[i].IsNull())
                _device.DestroyImageView(_clipmapViews[i], null);
            if (!_clipmapImages[i].IsNull())
                _allocator.DestroyImage(_clipmapImages[i], _clipmapImageAllocations[i]);
            if (!_clipmapScratchViews[i].IsNull())
                _device.DestroyImageView(_clipmapScratchViews[i], null);
            if (!_clipmapScratchImages[i].IsNull())
                _allocator.DestroyImage(_clipmapScratchImages[i], _clipmapScratchAllocations[i]);
        }

        _disposed = true;
    }
}
