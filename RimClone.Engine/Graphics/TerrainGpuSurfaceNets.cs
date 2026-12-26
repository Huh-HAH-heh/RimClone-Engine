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

namespace RimClone.Engine.Graphics;

/// <summary>
/// Fixed 32^3 Surface Nets validation mesh. Density stays in the source 3D
/// image; vertices, indices, counters and the indexed-indirect command stay
/// device-local. No geometry readback or CPU mesh conversion is performed.
/// </summary>
internal sealed unsafe class TerrainGpuSurfaceNets : IDisposable
{
    private const int CellCount = 32;
    private const int CellCountSquared = CellCount * CellCount;
    private const int CellCountCubed = CellCountSquared * CellCount;
    private const int SampleOffset = 16;
    private const int MaximumQuads = 3 * CellCount * (CellCount - 1) * (CellCount - 1);
    private const int MaximumIndices = MaximumQuads * 6;
    private const int VertexStride = 6 * sizeof(float);
    private const int CounterBytes = 2 * sizeof(uint);
    private const int IndirectCommandBytes = 5 * sizeof(uint);

    private const int VertexSlot = 0;
    private const int IndexSlot = 1;
    private const int CellMapSlot = 2;
    private const int CounterSlot = 3;
    private const int IndirectSlot = 4;
    private const int BufferCount = 5;

    private static readonly Vector4 SampleOriginSpacing = new(-32f, 8f, -32f, 1f);

    private readonly DeviceEx _device;
    private readonly VmaAllocator _allocator;
    private readonly VkImageView[] _densityViews = new VkImageView[2];
    private readonly VkBuffer[] _buffers = new VkBuffer[BufferCount];
    private readonly VmaAllocation[] _allocations = new VmaAllocation[BufferCount];
    private readonly int[] _bufferSizes =
    [
        CellCountCubed * VertexStride,
        MaximumIndices * sizeof(uint),
        CellCountCubed * sizeof(int),
        CounterBytes,
        IndirectCommandBytes
    ];

    private readonly VkDescriptorSet[] _descriptorSets = new VkDescriptorSet[2];
    private VkDescriptorSetLayout _descriptorSetLayout;
    private VkDescriptorPool _descriptorPool;
    private VkPipelineLayout _pipelineLayout;
    private VkPipeline _computePipeline;
    private bool _built;
    private bool _disposed;
    private long _buildRevision;

    private struct SurfacePushConstants
    {
        public int Mode;
        public int CellCount;
        public int SampleOffset;
        public int Padding;
        public Vector4 SampleOriginSpacing;
    }

    public TerrainGpuSurfaceNets(
        DeviceEx device,
        VmaAllocator allocator,
        VkImageView densityView0,
        VkImageView densityView1)
    {
        _device = device;
        _allocator = allocator;
        _densityViews[0] = densityView0;
        _densityViews[1] = densityView1;

        if (sizeof(TerrainGpuVertex) != VertexStride)
            throw new InvalidOperationException(
                "TerrainGpuVertex must be two tightly packed float3 values (24 bytes).");

        CreateBuffers();
        CreateDescriptors();
        CreateComputePipeline();

        TerrainDiagnostics.Gpu(
            $"SURFACE_NETS_GPU_READY cells={CellCount}^3 samples={CellCount + 1}^3 " +
            $"maxVertices={CellCountCubed} maxIndices={MaximumIndices} " +
            $"vertexBytes={_bufferSizes[VertexSlot]} indexBytes={_bufferSizes[IndexSlot]} " +
            "mode=storage-buffer indirect=true geometryReadback=false");
    }

    private void CreateBuffers()
    {
        VkBufferUsageFlags[] usages =
        [
            VkBufferUsageFlags.StorageBufferBit | VkBufferUsageFlags.VertexBufferBit,
            VkBufferUsageFlags.StorageBufferBit | VkBufferUsageFlags.IndexBufferBit,
            VkBufferUsageFlags.StorageBufferBit,
            VkBufferUsageFlags.StorageBufferBit,
            VkBufferUsageFlags.StorageBufferBit | VkBufferUsageFlags.IndirectBufferBit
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
                    $"GPU Surface Nets buffer allocation failed for slot {i}: {result}.");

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
            DescriptorCount = 2
        };
        poolSizes[1] = new VkDescriptorPoolSize
        {
            Type = VkDescriptorType.StorageBuffer,
            DescriptorCount = 2 * BufferCount
        };

        _descriptorPool = _device.CreateDescriptorPool(
            new VkDescriptorPoolCreateInfo
            {
                MaxSets = 2,
                PoolSizeCount = 2,
                PoolSizes = poolSizes
            },
            null);

        VkDescriptorSetLayout* layouts = stackalloc VkDescriptorSetLayout[2];
        layouts[0] = _descriptorSetLayout;
        layouts[1] = _descriptorSetLayout;
        _device.AllocateDescriptorSets(
            new VkDescriptorSetAllocateInfo
            {
                DescriptorPool = _descriptorPool,
                DescriptorSetCount = 2,
                SetLayouts = layouts
            },
            _descriptorSets);

        Span<VkDescriptorImageInfo> imageInfos = stackalloc VkDescriptorImageInfo[2];
        Span<VkDescriptorBufferInfo> bufferInfos =
            stackalloc VkDescriptorBufferInfo[2 * BufferCount];
        for (int set = 0; set < 2; set++)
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

        Span<VkWriteDescriptorSet> writes =
            stackalloc VkWriteDescriptorSet[2 * (BufferCount + 1)];
        fixed (VkDescriptorImageInfo* imageInfoPointer = imageInfos)
        fixed (VkDescriptorBufferInfo* bufferInfoPointer = bufferInfos)
        {
            for (int set = 0; set < 2; set++)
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
            ?? throw new InvalidOperationException(
                "Embedded TerrainSurfaceNets.comp shader was not found.");

        byte[] source = new byte[checked((int)stream.Length)];
        stream.ReadExactly(source);

        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();
        using var spirv = compiler.Compile(
            source,
            ShaderKind.ComputeShader,
            "terrain-surface-nets"u8,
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
                throw new InvalidOperationException(
                    $"GPU Surface Nets compute pipeline creation failed: {result}.");

            _computePipeline = pipelines[0];
        }
        finally
        {
            _device.DestroyShaderModule(module, null);
        }
    }

    public void RecordBuild(CommandBuffer commandBuffer, int densityImageIndex)
    {
        if ((uint)densityImageIndex > 1u)
            throw new ArgumentOutOfRangeException(nameof(densityImageIndex));

        if (_built)
            BarrierBeforeRebuild(commandBuffer);

        Dispatch(commandBuffer, densityImageIndex, mode: 0, 1, 1, 1);
        BarrierForCompute(commandBuffer);

        Dispatch(
            commandBuffer, densityImageIndex, mode: 1,
            CellCount / 4, CellCount / 4, CellCount / 4);
        BarrierForCompute(commandBuffer);

        Dispatch(
            commandBuffer, densityImageIndex, mode: 2,
            CellCount / 4, CellCount / 4, CellCount / 4);
        BarrierForCompute(commandBuffer);

        Dispatch(commandBuffer, densityImageIndex, mode: 3, 1, 1, 1);
        BarrierForGraphics(commandBuffer);

        _built = true;
        _buildRevision++;
        TerrainDiagnostics.Gpu(
            $"SURFACE_NETS_GPU_DISPATCH revision={_buildRevision} densityImage={densityImageIndex} " +
            $"cells={CellCountCubed} edgeOwners={CellCountCubed * 3} " +
            $"maxIndices={MaximumIndices} passes=reset,vertices,quads,indirect-finalize");
    }

    private void Dispatch(
        CommandBuffer commandBuffer,
        int descriptorSetIndex,
        int mode,
        int groupsX,
        int groupsY,
        int groupsZ)
    {
        SurfacePushConstants constants = new()
        {
            Mode = mode,
            CellCount = CellCount,
            SampleOffset = SampleOffset,
            SampleOriginSpacing = SampleOriginSpacing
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
        commandBuffer.Dispatch(groupsX, groupsY, groupsZ);
    }

    private void BarrierBeforeRebuild(CommandBuffer commandBuffer)
    {
        // The buffers are persistent across frames. Wait for the previous
        // indirect draw and vertex/index fetches before compute overwrites them.
        VkMemoryBarrier barrier = new()
        {
            SrcAccessMask =
                VkAccessFlags.VertexAttributeReadBit |
                VkAccessFlags.IndexReadBit |
                VkAccessFlags.IndirectCommandReadBit |
                VkAccessFlags.ShaderWriteBit,
            DstAccessMask = VkAccessFlags.ShaderWriteBit
        };

        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.VertexInputBit |
                VkPipelineStageFlags.DrawIndirectBit |
                VkPipelineStageFlags.ComputeShaderBit,
            VkPipelineStageFlags.ComputeShaderBit,
            VkDependencyFlags.None,
            [barrier],
            [],
            []);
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
            [barrier],
            [],
            []);
    }

    private void BarrierForGraphics(CommandBuffer commandBuffer)
    {
        Span<VkBufferMemoryBarrier> barriers = stackalloc VkBufferMemoryBarrier[3];
        barriers[0] = CreateBufferBarrier(
            _buffers[VertexSlot],
            _bufferSizes[VertexSlot],
            VkAccessFlags.VertexAttributeReadBit);
        barriers[1] = CreateBufferBarrier(
            _buffers[IndexSlot],
            _bufferSizes[IndexSlot],
            VkAccessFlags.IndexReadBit);
        barriers[2] = CreateBufferBarrier(
            _buffers[IndirectSlot],
            _bufferSizes[IndirectSlot],
            VkAccessFlags.IndirectCommandReadBit);

        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.ComputeShaderBit,
            VkPipelineStageFlags.VertexInputBit | VkPipelineStageFlags.DrawIndirectBit,
            VkDependencyFlags.None,
            [],
            barriers,
            []);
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

    public bool DrawIndirect(CommandBuffer commandBuffer, VkPipeline terrainPipeline)
    {
        if (!_built)
            return false;

        commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, terrainPipeline);
        commandBuffer.BindVertexBuffers(
            0,
            [_buffers[VertexSlot]],
            [new ByteSize64(0)]);
        commandBuffer.BindIndexBuffer(
            _buffers[IndexSlot],
            ByteSize.Zero,
            VkIndexType.UInt32);

        commandBuffer.PInvoke.vkCmdDrawIndexedIndirect.Invoke(
            commandBuffer.Handle,
            _buffers[IndirectSlot],
            new ByteSize64(0),
            1,
            IndirectCommandBytes);
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        for (int i = 0; i < BufferCount; i++)
        {
            if (!_buffers[i].IsNull())
                _allocator.DestroyBuffer(_buffers[i], _allocations[i]);
        }

        if (!_computePipeline.IsNull())
            _device.DestroyPipeline(_computePipeline, null);
        if (!_pipelineLayout.IsNull())
            _device.DestroyPipelineLayout(_pipelineLayout, null);
        if (!_descriptorPool.IsNull())
            _device.DestroyDescriptorPool(_descriptorPool, null);
        if (!_descriptorSetLayout.IsNull())
            _device.DestroyDescriptorSetLayout(_descriptorSetLayout, null);

        _disposed = true;
    }
}
