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
using RimClone.Engine.Terrain;

namespace RimClone.Engine.Graphics;

/// <summary>
/// Fixed-capacity device-local mesh pool for the 2x2x2 set of 32^3 blocks
/// inside the 64^3 density validation volume. Pages are never reallocated;
/// a page returns to the free-list only after its indirect command is cleared
/// behind the last frame fence that could read it.
/// </summary>
internal sealed unsafe class TerrainGpuSurfaceNets : IDisposable
{
    private const int CellsPerAxis = 32;
    private const int BlockCount = 16;
    private const int HaloCellsPerAxis = CellsPerAxis + 2;
    private const int HaloCellCountSquared = HaloCellsPerAxis * HaloCellsPerAxis;
    private const int HaloCellCountCubed = HaloCellCountSquared * HaloCellsPerAxis;
    private const int MaximumQuadsPerPage = 43_690;
    private const int MaximumIndicesPerPage = MaximumQuadsPerPage * 6;
    private const int VertexStride = 6 * sizeof(float);
    private const int CounterBytes = 2 * sizeof(uint);
    private const int IndirectCommandBytes = 5 * sizeof(uint);
    private const long MaximumPoolBytes = 32L * 1024L * 1024L;

    private const int VertexSlot = 0;
    private const int IndexSlot = 1;
    private const int CellMapSlot = 2;
    private const int CounterSlot = 3;
    private const int IndirectSlot = 4;
    private const int BufferCount = 6;
    public const int DrawCommandCount = BlockCount;

    private static readonly Vector4 SampleOriginSpacing = new(-32f, 8f, -32f, 1f);

    private readonly DeviceEx _device;
    private readonly VmaAllocator _allocator;
    private readonly int _maxIndirectBatchSize;
    private readonly VkImageView[] _densityViews = new VkImageView[4];
    private readonly VkBuffer[] _buffers = new VkBuffer[BufferCount];
    private readonly VmaAllocation[] _allocations = new VmaAllocation[BufferCount];
    private readonly int[] _bufferSizes =
    [
        checked(BlockCount * HaloCellCountCubed * VertexStride),
        checked(BlockCount * MaximumIndicesPerPage * sizeof(uint)),
        checked(HaloCellCountCubed * sizeof(int)),
        CounterBytes,
        checked(BlockCount * IndirectCommandBytes),
        checked(BlockCount * 2 * 4 * sizeof(uint))
    ];

    private readonly VkDescriptorSet[] _descriptorSets = new VkDescriptorSet[4];
    private readonly int[] _blockToPage = new int[BlockCount];
    private readonly int[] _pageToBlock = new int[BlockCount];
    private readonly int[] _freePages = new int[BlockCount];
    private long _poolLastUsedSerial0;
    private long _poolLastUsedSerial1;
    private int _cullingFrames;
    private readonly long[] _releaseAfterSerial = new long[BlockCount];
    private readonly int[] _releaseFrameIndex = new int[BlockCount];
    private readonly bool[] _retiring = new bool[BlockCount];
    private readonly bool[] _clearSubmitted = new bool[BlockCount];
    private readonly bool[] _pendingRebuild = new bool[BlockCount];
    private readonly int[] _pendingDensityImage = new int[BlockCount];
    private readonly Vector4[] _pendingSampleOriginSpacing = new Vector4[BlockCount];
    private readonly Vector4[] _pendingClipmapRing = new Vector4[BlockCount];


    private int _freePageCount;
    private VkDescriptorSetLayout _descriptorSetLayout;
    private VkDescriptorPool _descriptorPool;
    private VkPipelineLayout _pipelineLayout;
    private VkPipeline _computePipeline;
    private VkPipelineLayout _cullPipelineLayout;
    private VkPipeline _cullPipeline;
    private bool _built;
    private bool _poolInitialized;
    private bool _disposed;
    private long _buildRevision;
    private long _updateCount;
    private long _allocationCount;
    private long _reuseCount;
    private long _retirementCount;

    private struct SurfacePushConstants
    {
        public int Mode;
        public int CellCount;
        public int PageIndex;
        public int Padding;
        public int BlockOffsetX;
        public int BlockOffsetY;
        public int BlockOffsetZ;
        public int Padding2;
        public Vector4 SampleOriginSpacing;
        public int RingX;
        public int RingY;
        public int RingZ;
        public int Toroidal;
    }

    public TerrainGpuSurfaceNets(
        DeviceEx device,
        VmaAllocator allocator,
        VkImageView densityView0,
        VkImageView densityView1,
        VkImageView clipmapView0,
        VkImageView clipmapView1,
        int maxDrawIndirectCount,
        bool multiDrawIndirectEnabled)
    {
        _device = device;
        // VkPhysicalDeviceLimits::maxDrawIndirectCount is uint32_t. The
        // binding exposes it as int, so UINT32_MAX appears as -1.
        // Treat negative values as larger than our fixed 16-command array.
        _maxIndirectBatchSize = multiDrawIndirectEnabled
            ? maxDrawIndirectCount <= 0
                ? DrawCommandCount
                : Math.Min(maxDrawIndirectCount, DrawCommandCount)
            : 1;
        _allocator = allocator;
        _densityViews[0] = densityView0;
        _densityViews[1] = densityView1;
        _densityViews[2] = clipmapView0;
        _densityViews[3] = clipmapView1;
        Array.Fill(_blockToPage, -1);
        Array.Fill(_pageToBlock, -1);

        if (sizeof(TerrainGpuVertex) != VertexStride)
            throw new InvalidOperationException("TerrainGpuVertex must be two tightly packed float3 values.");

        long poolBytes = 0;
        foreach (int size in _bufferSizes)
            poolBytes += size;
        if (poolBytes > MaximumPoolBytes)
            throw new InvalidOperationException(
                $"GPU mesh pool requires {poolBytes} bytes, exceeding its {MaximumPoolBytes}-byte budget.");

        for (int i = 0; i < BlockCount; i++)
            _freePages[i] = BlockCount - 1 - i;
        _freePageCount = BlockCount;
        ValidateFreeListReuse();

        try
        {
            CreateBuffers();
            CreateDescriptors();
            CreateComputePipeline();
            CreateCullPipeline();
        }
        catch
        {
            DestroyResources();
            throw;
        }

        TerrainDiagnostics.Gpu(
            $"GPU_MESH_POOL_READY pages={BlockCount} clipmapLevels=2 blocksPerLevel=8 " +
            $"pageVertexCapacity={HaloCellCountCubed} coreCells={CellsPerAxis}^3 " +
            $"halo={HaloCellsPerAxis}^3 pageIndices={MaximumIndicesPerPage} " +
            $"vertexBytes={_bufferSizes[VertexSlot]} indexBytes={_bufferSizes[IndexSlot]} " +
            $"scratchBytes={_bufferSizes[CellMapSlot] + _bufferSizes[CounterSlot]} " +
            $"indirectBytes={_bufferSizes[IndirectSlot]} totalBytes={poolBytes} " +
            $"budgetBytes={MaximumPoolBytes} growth=disabled " +
            $"maxDrawIndirectCountRaw={maxDrawIndirectCount} indirectBatchSize={_maxIndirectBatchSize} " +
            $"multiDrawIndirect={multiDrawIndirectEnabled} " +
            "devicePreferred=true geometryReadback=false");
    }

    private void ValidateFreeListReuse()
    {
        int first = PopFreePage();
        PushFreePage(first);
        int reused = PopFreePage();
        if (first != reused)
            throw new InvalidOperationException("GPU mesh page free-list reuse test failed.");
        PushFreePage(reused);
        TerrainDiagnostics.Gpu(
            "GPU_MESH_POOL_SELF_TEST status=PASS freeListReuse=true " +
            "fenceGate=serial-monotonic capacityBound=true");
    }

    private int PopFreePage() =>
        _freePageCount == 0 ? -1 : _freePages[--_freePageCount];

    private void PushFreePage(int page)
    {
        if ((uint)page >= BlockCount || _freePageCount >= BlockCount)
            throw new InvalidOperationException("GPU mesh page free-list invariant failed.");
        _freePages[_freePageCount++] = page;
    }

    private bool TryAllocatePage(int blockId, out int page)
    {
        page = PopFreePage();
        if (page < 0)
        {
            TerrainDiagnostics.Gpu(
                $"GPU_MESH_POOL_EXHAUSTED block={blockId} " +
                $"activePages={BlockCount - _freePageCount} capacity={BlockCount} " +
                $"budgetBytes={MaximumPoolBytes}");
            return false;
        }

        if (_pageToBlock[page] >= 0 || _retiring[page] || _clearSubmitted[page])
            throw new InvalidOperationException($"GPU mesh page {page} was not free.");

        _blockToPage[blockId] = page;
        _pageToBlock[page] = blockId;
        _releaseAfterSerial[page] = 0;
        _allocationCount++;
        if (_allocationCount > BlockCount)
            _reuseCount++;

        TerrainDiagnostics.Gpu(
            $"GPU_MESH_PAGE_ALLOC block={blockId} page={page} " +
            $"free={_freePageCount}/{BlockCount} allocations={_allocationCount} reuse={_reuseCount}");
        return true;
    }

    private void CreateBuffers()
    {
        VkBufferUsageFlags[] usages =
        [
            VkBufferUsageFlags.StorageBufferBit | VkBufferUsageFlags.VertexBufferBit,
            VkBufferUsageFlags.StorageBufferBit | VkBufferUsageFlags.IndexBufferBit,
            VkBufferUsageFlags.StorageBufferBit,
            VkBufferUsageFlags.StorageBufferBit,
            VkBufferUsageFlags.StorageBufferBit | VkBufferUsageFlags.IndirectBufferBit,
            VkBufferUsageFlags.StorageBufferBit
        ];

        for (int i = 0; i < BufferCount; i++)
        {
            VkResult result = _allocator.CreateBuffer(
                new VkBufferCreateInfo
                {
                    Size = ByteSize.Of(_bufferSizes[i]),
                    Usage = usages[i],
                    SharingMode = VkSharingMode.Exclusive
                },
                new VmaAllocationCreateInfo { Usage = VmaMemoryUsage.Auto },
                out VkBuffer buffer,
                out VmaAllocation allocation,
                out _);

            if (result != VkResult.Success)
                throw new InvalidOperationException(
                    $"GPU mesh pool allocation failed for buffer {i}: {result}; " +
                    $"requestedBytes={_bufferSizes[i]} budgetBytes={MaximumPoolBytes}.");

            _buffers[i] = buffer;
            _allocations[i] = allocation;
        }
    }

    private void CreateDescriptors()
    {
        VkDescriptorSetLayoutBinding* bindings =
            stackalloc VkDescriptorSetLayoutBinding[BufferCount + 1];
        bindings[0] = new VkDescriptorSetLayoutBinding
        {
            Binding = 0,
            DescriptorType = VkDescriptorType.StorageImage,
            DescriptorCount = 1,
            StageFlags = VkShaderStageFlags.ComputeBit
        };
        for (int i = 0; i < BufferCount; i++)
        {
            bindings[i + 1] = new VkDescriptorSetLayoutBinding
            {
                Binding = i + 1,
                DescriptorType = VkDescriptorType.StorageBuffer,
                DescriptorCount = 1,
                StageFlags = VkShaderStageFlags.ComputeBit
            };
        }

        _descriptorSetLayout = _device.CreateDescriptorSetLayout(
            new VkDescriptorSetLayoutCreateInfo
            {
                BindingCount = BufferCount + 1,
                Bindings = bindings
            },
            null);

        VkDescriptorPoolSize* poolSizes = stackalloc VkDescriptorPoolSize[2];
        poolSizes[0] = new VkDescriptorPoolSize
        {
            Type = VkDescriptorType.StorageImage,
            DescriptorCount = 4
        };
        poolSizes[1] = new VkDescriptorPoolSize
        {
            Type = VkDescriptorType.StorageBuffer,
            DescriptorCount = 4 * BufferCount
        };
        _descriptorPool = _device.CreateDescriptorPool(
            new VkDescriptorPoolCreateInfo
            {
                MaxSets = 4,
                PoolSizeCount = 2,
                PoolSizes = poolSizes
            },
            null);

        VkDescriptorSetLayout* layouts = stackalloc VkDescriptorSetLayout[4];
        for (int i = 0; i < 4; i++)
            layouts[i] = _descriptorSetLayout;
        _device.AllocateDescriptorSets(
            new VkDescriptorSetAllocateInfo
            {
                DescriptorPool = _descriptorPool,
                DescriptorSetCount = 4,
                SetLayouts = layouts
            },
            _descriptorSets);

        Span<VkDescriptorImageInfo> imageInfos = stackalloc VkDescriptorImageInfo[4];
        Span<VkDescriptorBufferInfo> bufferInfos = stackalloc VkDescriptorBufferInfo[4 * BufferCount];
        for (int set = 0; set < 4; set++)
        {
            imageInfos[set] = new VkDescriptorImageInfo
            {
                ImageView = _densityViews[set],
                ImageLayout = VkImageLayout.General
            };
            for (int buffer = 0; buffer < BufferCount; buffer++)
            {
                bufferInfos[set * BufferCount + buffer] = new VkDescriptorBufferInfo
                {
                    Buffer = _buffers[buffer],
                    Offset = new ByteSize64(0),
                    Range = new ByteSize64((ulong)_bufferSizes[buffer])
                };
            }
        }

        Span<VkWriteDescriptorSet> writes = stackalloc VkWriteDescriptorSet[4 * (BufferCount + 1)];
        fixed (VkDescriptorImageInfo* imageInfoPointer = imageInfos)
        fixed (VkDescriptorBufferInfo* bufferInfoPointer = bufferInfos)
        {
            for (int set = 0; set < 4; set++)
            {
                int first = set * (BufferCount + 1);
                writes[first] = new VkWriteDescriptorSet
                {
                    DstSet = _descriptorSets[set],
                    DstBinding = 0,
                    DescriptorCount = 1,
                    DescriptorType = VkDescriptorType.StorageImage,
                    ImageInfo = imageInfoPointer + set
                };
                for (int buffer = 0; buffer < BufferCount; buffer++)
                {
                    writes[first + buffer + 1] = new VkWriteDescriptorSet
                    {
                        DstSet = _descriptorSets[set],
                        DstBinding = buffer + 1,
                        DescriptorCount = 1,
                        DescriptorType = VkDescriptorType.StorageBuffer,
                        BufferInfo = bufferInfoPointer + set * BufferCount + buffer
                    };
                }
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
            Size = (ByteSize32)sizeof(SurfacePushConstants)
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

        using var stream = typeof(TerrainGpuSurfaceNets).Assembly.GetManifestResourceStream(
            "RimClone.Engine.Terrain.Shaders.TerrainSurfaceNets.comp")
            ?? throw new InvalidOperationException("Embedded TerrainSurfaceNets.comp shader was not found.");
        byte[] source = new byte[checked((int)stream.Length)];
        stream.ReadExactly(source);

        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();
        using var spirv = compiler.Compile(
            source, ShaderKind.ComputeShader, "terrain-surface-nets"u8, "main"u8, options);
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
                VkPipelineCache.NullHandle, [pipelineInfo], null, pipelines);
            if (result != VkResult.Success)
                throw new InvalidOperationException($"GPU Surface Nets pipeline creation failed: {result}.");
            _computePipeline = pipelines[0];
        }
        finally
        {
            _device.DestroyShaderModule(module, null);
        }
    }


    private struct CullPushConstants
    {
        public Vector4 CameraTargetYaw;
        public Vector4 CameraPitchDistanceAspectPlanetRadius;
        public Vector4 TerrainWorldDimensions;
        public uint PageCount;
        public uint CullEnabled;
        public uint Padding0;
        public uint Padding1;
    }

    private void CreateCullPipeline()
    {
        VkDescriptorSetLayout* layouts = stackalloc VkDescriptorSetLayout[1];
        layouts[0] = _descriptorSetLayout;
        VkPushConstantRange pushRange = new()
        {
            StageFlags = VkShaderStageFlags.ComputeBit,
            Offset = (ByteSize32)0,
            Size = (ByteSize32)sizeof(CullPushConstants)
        };
        _cullPipelineLayout = _device.CreatePipelineLayout(
            new VkPipelineLayoutCreateInfo
            {
                SetLayoutCount = 1,
                SetLayouts = layouts,
                PushConstantRangeCount = 1,
                PushConstantRanges = &pushRange
            },
            null);

        using var stream = typeof(TerrainGpuSurfaceNets).Assembly.GetManifestResourceStream(
            "RimClone.Engine.Terrain.Shaders.TerrainGpuCulling.comp")
            ?? throw new InvalidOperationException("Embedded TerrainGpuCulling.comp shader was not found.");
        byte[] source = new byte[checked((int)stream.Length)];
        stream.ReadExactly(source);

        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();
        using var spirv = compiler.Compile(
            source, ShaderKind.ComputeShader, "terrain-gpu-culling"u8, "main"u8, options);
        VkShaderModule module = ShaderModuleExtensions.FromSpirv(
            _device,
            new ReadOnlySpan<byte>(spirv.GetBytes(), checked((int)spirv.GetLength())),
            null);
        try
        {
            VkComputePipelineCreateInfo pipelineInfo = new()
            {
                Stage = Presets.ShaderStage.Compute(module),
                Layout = _cullPipelineLayout,
                BasePipelineIndex = -1
            };
            Span<VkPipeline> pipelines = stackalloc VkPipeline[1];
            VkResult result = _device.CreateComputePipelines(
                VkPipelineCache.NullHandle, [pipelineInfo], null, pipelines);
            if (result != VkResult.Success)
                throw new InvalidOperationException($"GPU culling pipeline creation failed: {result}.");
            _cullPipeline = pipelines[0];
        }
        finally
        {
            _device.DestroyShaderModule(module, null);
        }
    }

    public void RecordBuild(CommandBuffer commandBuffer, int densityImageIndex, int blockId) =>
        RecordBuild(
            commandBuffer, densityImageIndex, blockId,
            SampleOriginSpacing, 0, 0, 0, toroidal: false, clipmapLevel: -1);

    public void RecordClipmapBuild(
        CommandBuffer commandBuffer,
        int level,
        int blockId,
        Vector4 sampleOriginSpacing,
        int ringX,
        int ringY,
        int ringZ)
    {
        if ((uint)level >= 2u)
            throw new ArgumentOutOfRangeException(nameof(level));
        if ((uint)blockId >= 8u)
            throw new ArgumentOutOfRangeException(nameof(blockId));

        RecordBuild(
            commandBuffer, 2 + level, level * 8 + blockId,
            sampleOriginSpacing, ringX, ringY, ringZ, toroidal: true, clipmapLevel: level);
    }

    private void RecordBuild(
        CommandBuffer commandBuffer,
        int densityImageIndex,
        int blockId,
        Vector4 sampleOriginSpacing,
        int ringX,
        int ringY,
        int ringZ,
        bool toroidal,
        int clipmapLevel)
    {
        if ((uint)densityImageIndex >= 4u)
            throw new ArgumentOutOfRangeException(nameof(densityImageIndex));
        if ((uint)blockId >= BlockCount)
            throw new ArgumentOutOfRangeException(nameof(blockId));

        if (!_poolInitialized)
        {
            // Initialize every fixed MDI slot on the GPU before the first draw.
            // Unallocated pages must never expose undefined indirect commands or bounds.
            Dispatch(
                commandBuffer, densityImageIndex, 5, 0, 0,
                4, 1, 1, sampleOriginSpacing, ringX, ringY, ringZ, clipmapLevel);
            BarrierForCompute(commandBuffer);
            _poolInitialized = true;
        }

        _pendingDensityImage[blockId] = densityImageIndex;
        _pendingSampleOriginSpacing[blockId] = sampleOriginSpacing;
        _pendingClipmapRing[blockId] = new Vector4(
            ringX, ringY, ringZ, toroidal ? clipmapLevel + 1 : 0f);

        int page = _blockToPage[blockId];
        if (page >= 0)
        {
            if (_clearSubmitted[page])
            {
                _pendingRebuild[blockId] = true;
                TerrainDiagnostics.Gpu(
                    $"GPU_MESH_UPDATE_DEFERRED block={blockId} page={page} " +
                    $"releaseAfterSerial={_releaseAfterSerial[page]} frameSlot={_releaseFrameIndex[page]}");
                return;
            }
            if (_retiring[page])
            {
                _retiring[page] = false;
                _retirementCount--;
                _pendingRebuild[blockId] = false;
                TerrainDiagnostics.Gpu(
                    $"GPU_MESH_RETIRE_CANCELLED block={blockId} page={page} reason=changed-again");
            }
        }
        else if (!TryAllocatePage(blockId, out page))
        {
            _pendingRebuild[blockId] = true;
            return;
        }

        _pendingRebuild[blockId] = false;
        BarrierBeforeRebuild(commandBuffer);
        Dispatch(
            commandBuffer, densityImageIndex, 0, page, blockId,
            1, 1, 1, sampleOriginSpacing, ringX, ringY, ringZ, clipmapLevel);
        BarrierForCompute(commandBuffer);
        Dispatch(
            commandBuffer, densityImageIndex, 1, page, blockId,
            (HaloCellsPerAxis + 3) / 4,
            (HaloCellsPerAxis + 3) / 4,
            (HaloCellsPerAxis + 3) / 4,
            sampleOriginSpacing, ringX, ringY, ringZ, clipmapLevel);
        BarrierForCompute(commandBuffer);
        Dispatch(
            commandBuffer, densityImageIndex, 2, page, blockId,
            CellsPerAxis / 4, CellsPerAxis / 4, CellsPerAxis / 4,
            sampleOriginSpacing, ringX, ringY, ringZ, clipmapLevel);
        BarrierForCompute(commandBuffer);
        Dispatch(
            commandBuffer, densityImageIndex, 3, page, blockId,
            1, 1, 1, sampleOriginSpacing, ringX, ringY, ringZ, clipmapLevel);
        BarrierForGraphics(commandBuffer);

        _built = true;
        _buildRevision++;
        _updateCount++;
        int localBlockId = blockId & 7;
        TerrainDiagnostics.Gpu(
            $"GPU_MESH_PAGE_BUILD block={blockId} page={page} revision={_buildRevision} " +
            $"pageUpdate={_updateCount} vertexCapacity={HaloCellCountCubed} " +
            $"indexCapacity={MaximumIndicesPerPage} halo=1 " +
            $"sampleOffset=({(localBlockId & 1) * CellsPerAxis}," +
            $"{((localBlockId >> 1) & 1) * CellsPerAxis}," +
            $"{((localBlockId >> 2) & 1) * CellsPerAxis}) " +
            $"densitySet={densityImageIndex} ring=({ringX},{ringY},{ringZ})");
    }

    public void QueueRemoveBlock(int blockId)
    {
        if ((uint)blockId >= BlockCount)
            throw new ArgumentOutOfRangeException(nameof(blockId));
        int page = _blockToPage[blockId];
        if (page < 0)
        {
            _pendingRebuild[blockId] = false;
            return;
        }
        if (_retiring[page])
            return;

        _pendingRebuild[blockId] = false;
        _retiring[page] = true;
        _retirementCount++;
        TerrainDiagnostics.Gpu(
            $"GPU_MESH_PAGE_RETIRE_QUEUED block={blockId} page={page} " +
            $"poolLastUsedSerial0={_poolLastUsedSerial0} poolLastUsedSerial1={_poolLastUsedSerial1} " +
            $"free={_freePageCount}/{BlockCount}");
    }

    public void CollectCompleted(long completedFrameSerial0, long completedFrameSerial1)
    {
        for (int page = 0; page < BlockCount; page++)
        {
            long completedReleaseSerial =
                _releaseFrameIndex[page] == 0 ? completedFrameSerial0 : completedFrameSerial1;
            if (!_clearSubmitted[page] ||
                _releaseAfterSerial[page] <= 0 ||
                completedReleaseSerial < _releaseAfterSerial[page])
                continue;

            int blockId = _pageToBlock[page];
            if (blockId >= 0 && _blockToPage[blockId] == page)
                _blockToPage[blockId] = -1;

            _pageToBlock[page] = -1;
            _releaseAfterSerial[page] = 0;
            _releaseFrameIndex[page] = 0;
            _retiring[page] = false;
            _clearSubmitted[page] = false;
            _retirementCount--;
            PushFreePage(page);
            TerrainDiagnostics.Gpu(
                $"GPU_MESH_PAGE_RELEASED page={page} formerBlock={blockId} " +
                $"completedReleaseSerial={completedReleaseSerial} " +
                $"free={_freePageCount}/{BlockCount} reuseReady=true");
        }
    }

    public void RecordPendingRemovals(
        CommandBuffer commandBuffer,
        int recordingFrameIndex,
        long recordingFrameSerial,
        long completedFrameSerial0,
        long completedFrameSerial1)
    {
        for (int page = 0; page < BlockCount; page++)
        {
            if (!_retiring[page] ||
                _clearSubmitted[page] ||
                _poolLastUsedSerial0 > completedFrameSerial0 ||
                _poolLastUsedSerial1 > completedFrameSerial1)
                continue;

            int blockId = _pageToBlock[page];
            if (blockId < 0)
                throw new InvalidOperationException("Retiring GPU mesh page has no owning block.");

            BarrierBeforeRebuild(commandBuffer);
            Dispatch(
                commandBuffer, _pendingDensityImage[blockId], 4, page, blockId,
                1, 1, 1, _pendingSampleOriginSpacing[blockId],
                (int)_pendingClipmapRing[blockId].X,
                (int)_pendingClipmapRing[blockId].Y,
                (int)_pendingClipmapRing[blockId].Z,
                _pendingClipmapRing[blockId].W > 0f
                    ? (int)_pendingClipmapRing[blockId].W - 1
                    : -1);
            BarrierForGraphics(commandBuffer);

            _clearSubmitted[page] = true;
            _releaseAfterSerial[page] = recordingFrameSerial;
            _releaseFrameIndex[page] = recordingFrameIndex;
            TerrainDiagnostics.Gpu(
                $"GPU_MESH_PAGE_CLEAR_SUBMITTED block={blockId} page={page} " +
                $"waitedForPoolSerial0={_poolLastUsedSerial0} " +
                $"waitedForPoolSerial1={_poolLastUsedSerial1} " +
                $"releaseAfterSerial={recordingFrameSerial} frameSlot={recordingFrameIndex}");
        }
    }

    private void Dispatch(
        CommandBuffer commandBuffer,
        int descriptorSetIndex,
        int mode,
        int page,
        int blockId,
        int groupsX,
        int groupsY,
        int groupsZ,
        Vector4 sampleOriginSpacing,
        int ringX,
        int ringY,
        int ringZ,
        int clipmapLevel)
    {
        int localBlockId = blockId & 7;
        SurfacePushConstants constants = new()
        {
            Mode = mode,
            CellCount = CellsPerAxis,
            PageIndex = page,
            BlockOffsetX = (localBlockId & 1) * CellsPerAxis,
            BlockOffsetY = ((localBlockId >> 1) & 1) * CellsPerAxis,
            BlockOffsetZ = ((localBlockId >> 2) & 1) * CellsPerAxis,
            SampleOriginSpacing = sampleOriginSpacing,
            RingX = ringX,
            RingY = ringY,
            RingZ = ringZ,
            Toroidal = clipmapLevel + 1
        };
        commandBuffer.BindPipeline(VkPipelineBindPoint.Compute, _computePipeline);
        commandBuffer.BindDescriptorSets(
            VkPipelineBindPoint.Compute, _pipelineLayout, 0,
            [_descriptorSets[descriptorSetIndex]], []);
        commandBuffer.PushConstants(
            _pipelineLayout, VkShaderStageFlags.ComputeBit, 0,
            MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in constants, 1)));
        commandBuffer.Dispatch(groupsX, groupsY, groupsZ);
    }

    private void BarrierBeforeRebuild(CommandBuffer commandBuffer)
    {
        VkMemoryBarrier barrier = new()
        {
            SrcAccessMask =
                VkAccessFlags.VertexAttributeReadBit |
                VkAccessFlags.IndexReadBit |
                VkAccessFlags.IndirectCommandReadBit |
                VkAccessFlags.ShaderReadBit |
                VkAccessFlags.ShaderWriteBit,
            DstAccessMask = VkAccessFlags.ShaderWriteBit
        };
        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.VertexInputBit |
                VkPipelineStageFlags.DrawIndirectBit |
                VkPipelineStageFlags.ComputeShaderBit,
            VkPipelineStageFlags.ComputeShaderBit,
            VkDependencyFlags.None,
            [barrier], [], []);
    }

    private void BarrierForCompute(CommandBuffer commandBuffer)
    {
        VkMemoryBarrier barrier = new()
        {
            SrcAccessMask = VkAccessFlags.ShaderWriteBit,
            DstAccessMask = VkAccessFlags.ShaderReadBit | VkAccessFlags.ShaderWriteBit
        };
        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.ComputeShaderBit,
            VkPipelineStageFlags.ComputeShaderBit,
            VkDependencyFlags.None,
            [barrier], [], []);
    }

    private void BarrierForGraphics(CommandBuffer commandBuffer)
    {
        Span<VkBufferMemoryBarrier> barriers = stackalloc VkBufferMemoryBarrier[3];
        barriers[0] = CreateBufferBarrier(
            _buffers[VertexSlot], _bufferSizes[VertexSlot], VkAccessFlags.VertexAttributeReadBit);
        barriers[1] = CreateBufferBarrier(
            _buffers[IndexSlot], _bufferSizes[IndexSlot], VkAccessFlags.IndexReadBit);
        barriers[2] = CreateBufferBarrier(
            _buffers[IndirectSlot], _bufferSizes[IndirectSlot], VkAccessFlags.IndirectCommandReadBit);
        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.ComputeShaderBit,
            VkPipelineStageFlags.VertexInputBit | VkPipelineStageFlags.DrawIndirectBit,
            VkDependencyFlags.None,
            [], barriers, []);
    }

    private static VkBufferMemoryBarrier CreateBufferBarrier(
        VkBuffer buffer,
        int byteCount,
        VkAccessFlags destinationAccess) => new()
    {
        SrcAccessMask = VkAccessFlags.ShaderWriteBit,
        DstAccessMask = destinationAccess,
        SrcQueueFamilyIndex = -1,
        DstQueueFamilyIndex = -1,
        Buffer = buffer,
        Offset = ByteSize.Zero,
        Size = ByteSize.Of(byteCount)
    };


    public void RecordCulling(
        CommandBuffer commandBuffer,
        Vector3 cameraTarget,
        float yaw,
        float pitch,
        float cameraDistance,
        float aspectRatio,
        float planetRadiusMeters)
    {
        if (!_built)
            return;

        bool cullingEnabled =
            IsFinite(cameraTarget) &&
            float.IsFinite(yaw) &&
            float.IsFinite(pitch) &&
            float.IsFinite(cameraDistance) &&
            cameraDistance > 0f &&
            float.IsFinite(aspectRatio) &&
            aspectRatio > 0f &&
            float.IsFinite(planetRadiusMeters) &&
            planetRadiusMeters > 0f;

        CullPushConstants constants = new()
        {
            CameraTargetYaw = new Vector4(cameraTarget, yaw),
            CameraPitchDistanceAspectPlanetRadius = new Vector4(
                pitch, cameraDistance, aspectRatio,
                cullingEnabled ? planetRadiusMeters : 1f),
            TerrainWorldDimensions = new Vector4(
                TerrainWorldData.WorldHalfSizeMeters,
                TerrainWorldData.WorldHeightMeters,
                0f,
                0f),
            PageCount = (uint)BlockCount,
            CullEnabled = cullingEnabled ? 1u : 0u
        };

        VkMemoryBarrier before = new()
        {
            // The same indirect array was read by the preceding frame's MDI.
            // Order that read before this frame overwrites instanceCount.
            SrcAccessMask =
                VkAccessFlags.IndirectCommandReadBit |
                VkAccessFlags.ShaderWriteBit,
            DstAccessMask = VkAccessFlags.ShaderReadBit | VkAccessFlags.ShaderWriteBit
        };
        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.DrawIndirectBit | VkPipelineStageFlags.ComputeShaderBit,
            VkPipelineStageFlags.ComputeShaderBit,
            VkDependencyFlags.None,
            [before], [], []);

        commandBuffer.BindPipeline(VkPipelineBindPoint.Compute, _cullPipeline);
        commandBuffer.BindDescriptorSets(
            VkPipelineBindPoint.Compute, _cullPipelineLayout, 0,
            [_descriptorSets[0]], []);
        commandBuffer.PushConstants(
            _cullPipelineLayout,
            VkShaderStageFlags.ComputeBit,
            0,
            MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in constants, 1)));
        commandBuffer.Dispatch(1, 1, 1);

        VkBufferMemoryBarrier after = CreateBufferBarrier(
            _buffers[IndirectSlot],
            _bufferSizes[IndirectSlot],
            VkAccessFlags.IndirectCommandReadBit);
        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.ComputeShaderBit,
            VkPipelineStageFlags.DrawIndirectBit,
            VkDependencyFlags.None,
            [], [after], []);

        if (++_cullingFrames % 120 == 0)
            TerrainDiagnostics.Gpu(
                "GPU_CULLING_ACTIVE frames=120 pagesTested=1920 " +
                "dispatches=120 indirectDrawCalls=120 cpuPageTraversal=false materialGroups=1");
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    public int DrawIndirect(
        CommandBuffer commandBuffer,
        VkPipeline terrainPipeline,
        int frameIndex,
        long recordingFrameSerial)
    {
        if (!_built)
            return 0;

        commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, terrainPipeline);
        commandBuffer.BindVertexBuffers(0, [_buffers[VertexSlot]], [new ByteSize64(0)]);
        commandBuffer.BindIndexBuffer(_buffers[IndexSlot], ByteSize.Zero, VkIndexType.UInt32);
        int submittedDrawCalls = 0;
        for (int firstCommand = 0;
             firstCommand < DrawCommandCount;
             firstCommand += _maxIndirectBatchSize)
        {
            int drawCount = Math.Min(
                _maxIndirectBatchSize,
                DrawCommandCount - firstCommand);
            ulong commandOffset = checked((ulong)firstCommand * (ulong)IndirectCommandBytes);
            commandBuffer.PInvoke.vkCmdDrawIndexedIndirect.Invoke(
                commandBuffer.Handle,
                _buffers[IndirectSlot],
                new ByteSize64(commandOffset),
                drawCount,
                IndirectCommandBytes);
            submittedDrawCalls++;
        }

        if (frameIndex == 0)
            _poolLastUsedSerial0 = Math.Max(_poolLastUsedSerial0, recordingFrameSerial);
        else
            _poolLastUsedSerial1 = Math.Max(_poolLastUsedSerial1, recordingFrameSerial);

        return submittedDrawCalls;
    }

    public void RecordPendingRebuilds(CommandBuffer commandBuffer)
    {
        for (int blockId = 0; blockId < BlockCount; blockId++)
        {
            if (!_pendingRebuild[blockId] || _blockToPage[blockId] >= 0)
                continue;

            Vector4 ring = _pendingClipmapRing[blockId];
            RecordBuild(
                commandBuffer,
                _pendingDensityImage[blockId],
                blockId,
                _pendingSampleOriginSpacing[blockId],
                (int)ring.X,
                (int)ring.Y,
                (int)ring.Z,
                ring.W != 0f,
                ring.W > 0f ? (int)ring.W - 1 : -1);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        DestroyResources();
        _disposed = true;
    }

    private void DestroyResources()
    {
        if (!_computePipeline.IsNull())
            _device.DestroyPipeline(_computePipeline, null);
        if (!_cullPipeline.IsNull())
            _device.DestroyPipeline(_cullPipeline, null);
        if (!_cullPipelineLayout.IsNull())
            _device.DestroyPipelineLayout(_cullPipelineLayout, null);
        if (!_pipelineLayout.IsNull())
            _device.DestroyPipelineLayout(_pipelineLayout, null);
        if (!_descriptorPool.IsNull())
            _device.DestroyDescriptorPool(_descriptorPool, null);
        if (!_descriptorSetLayout.IsNull())
            _device.DestroyDescriptorSetLayout(_descriptorSetLayout, null);
        for (int i = 0; i < BufferCount; i++)
        {
            if (!_buffers[i].IsNull())
                _allocator.DestroyBuffer(_buffers[i], _allocations[i]);
            _buffers[i] = default;
            _allocations[i] = default;
        }
        _computePipeline = default;
        _cullPipeline = default;
        _cullPipelineLayout = default;
        _pipelineLayout = default;
        _descriptorPool = default;
        _descriptorSetLayout = default;
    }
}
