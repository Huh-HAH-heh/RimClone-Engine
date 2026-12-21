using System.Collections.Concurrent;
using System.Runtime.InteropServices;

using Brutal;
using Brutal.ShaderCApi;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;

using RimClone.Engine.Diagnostics;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.Graphics;

/// <summary>
/// Opt-in Phase 4A.0 compute path. It validates GPU regular-cell classification
/// against the current CPU Transvoxel convention without changing visible geometry.
/// Caller must complete the matching frame fence before reusing a slot.
/// </summary>
internal sealed unsafe class TerrainGpuSdfClassifier : IDisposable
{
    private const int FrameSlots = 2;
    private const int MaximumCellsPerAxis = 32;
    private const int MaximumPointsPerAxis = MaximumCellsPerAxis + 3;
    private const int MaximumSampleCount = MaximumPointsPerAxis * MaximumPointsPerAxis * MaximumPointsPerAxis;
    private const int MaximumCellCount = MaximumCellsPerAxis * MaximumCellsPerAxis * MaximumCellsPerAxis;
    private const int MaximumPendingBlocks = 16;
    private const int WorkgroupSize = 64;

    private readonly DeviceEx _device;
    private readonly VmaAllocator _allocator;
    private readonly ConcurrentQueue<TerrainGpuSourceSampleBlock> _pending = new();
    private readonly Slot[] _slots = [new(), new()];

    private DescriptorSetLayoutEx? _descriptorSetLayout;
    private DescriptorPoolEx? _descriptorPool;
    private VkPipelineLayout _pipelineLayout;
    private VkPipeline _pipeline;
    private int _pendingCount;
    private bool _disposed;

    private sealed class Slot
    {
        public VkBuffer SourceBuffer;
        public VmaAllocation SourceAllocation;
        public VmaAllocationInfo SourceInfo;

        public VkBuffer CaseBuffer;
        public VmaAllocation CaseAllocation;
        public VmaAllocationInfo CaseInfo;

        public VkBuffer ActiveCountBuffer;
        public VmaAllocation ActiveCountAllocation;
        public VmaAllocationInfo ActiveCountInfo;

        public VkDescriptorSet DescriptorSet;
        public TerrainGpuSourceSampleBlock? PendingSamples;
    }

    public TerrainGpuSdfClassifier(DeviceEx device, VmaAllocator allocator)
    {
        _device = device;
        _allocator = allocator;

        try
        {
            CreateDescriptorLayout();
            CreateDescriptorPool();
            CreatePipelineLayout();
            CreatePipeline();

            foreach (Slot slot in _slots)
            {
                CreateSlotBuffers(slot);
                slot.DescriptorSet = _device.AllocateDescriptorSet(
                    _descriptorPool!, _descriptorSetLayout!);
                UpdateSlotDescriptors(slot);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Enqueue(TerrainGpuSourceSampleBlock samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (_disposed)
        {
            samples.Dispose();
            return;
        }

        if (Interlocked.Increment(ref _pendingCount) > MaximumPendingBlocks)
        {
            Interlocked.Decrement(ref _pendingCount);
            TerrainDiagnostics.Gpu(
                $"GPU_SDF_CLASSIFY_DROP node={samples.Node} reason=queue-capacity");
            samples.Dispose();
            return;
        }

        _pending.Enqueue(samples);
    }

    public void CompleteFrame(int frameIndex)
    {
        Slot slot = _slots[frameIndex];
        TerrainGpuSourceSampleBlock? samples = slot.PendingSamples;
        if (samples is null)
            return;

        try
        {
            int cellCount = samples.ChunkCells * samples.ChunkCells * samples.ChunkCells;
            VkResult caseInvalidate = _allocator.InvalidateAllocation(
                slot.CaseAllocation, ByteSize.Zero, ByteSize.Of<uint>(cellCount));
            VkResult countInvalidate = _allocator.InvalidateAllocation(
                slot.ActiveCountAllocation, ByteSize.Zero, ByteSize.Of<uint>());
            if (caseInvalidate != VkResult.Success || countInvalidate != VkResult.Success)
                throw new InvalidOperationException(
                    $"VMA invalidate failed: cases={caseInvalidate}, active={countInvalidate}.");

            ReadOnlySpan<uint> actualCases = new(
                (void*)slot.CaseInfo.PMappedData, cellCount);
            uint actualActiveCount = *(uint*)(void*)slot.ActiveCountInfo.PMappedData;
            ReadOnlySpan<float> source = samples.Samples;

            int expectedActiveCount = 0;
            int mismatchCount = 0;
            int firstMismatch = -1;
            int cells = samples.ChunkCells;
            int points = samples.PointsPerAxis;
            int sliceStride = points * points;

            for (int index = 0; index < cellCount; index++)
            {
                int x = index % cells;
                int y = index / cells % cells;
                int z = index / (cells * cells);
                int baseIndex = x + 1 + (y + 1) * points + (z + 1) * sliceStride;

                uint expectedCode = 0;
                for (int corner = 0; corner < 8; corner++)
                {
                    int sampleIndex =
                        baseIndex +
                        (corner & 1) +
                        ((corner >> 1) & 1) * points +
                        ((corner >> 2) & 1) * sliceStride;

                    if (source[sampleIndex] < 0f)
                        expectedCode |= 1u << corner;
                }

                if (expectedCode != 0u && expectedCode != 255u)
                    expectedActiveCount++;

                if (actualCases[index] == expectedCode)
                    continue;

                mismatchCount++;
                if (firstMismatch < 0)
                    firstMismatch = index;
            }

            TerrainDiagnostics.Gpu(
                $"GPU_SDF_CLASSIFY {(mismatchCount == 0 && actualActiveCount == expectedActiveCount ? "OK" : "MISMATCH")} " +
                $"node={samples.Node} version={samples.SourceVersion} cells={cellCount} " +
                $"active={actualActiveCount}/{expectedActiveCount} mismatches={mismatchCount} " +
                $"first={firstMismatch}");
        }
        catch (Exception exception)
        {
            TerrainDiagnostics.Gpu(
                $"GPU_SDF_CLASSIFY_READBACK_ERROR node={samples.Node} " +
                $"type={exception.GetType().Name} message={exception.Message}");
        }
        finally
        {
            slot.PendingSamples = null;
            samples.Dispose();
        }
    }

    public void RecordNext(CommandBuffer commandBuffer, int frameIndex)
    {
        if (_disposed)
            return;

        Slot slot = _slots[frameIndex];
        if (slot.PendingSamples is not null)
            throw new InvalidOperationException(
                "GPU terrain classifier frame slot reused before its fence completed.");

        if (!_pending.TryDequeue(out TerrainGpuSourceSampleBlock? samples))
            return;

        Interlocked.Decrement(ref _pendingCount);

        if (samples.ChunkCells > MaximumCellsPerAxis ||
            samples.SampleCount > MaximumSampleCount)
        {
            TerrainDiagnostics.Gpu(
                $"GPU_SDF_CLASSIFY_DROP node={samples.Node} reason=capacity");
            samples.Dispose();
            return;
        }

        try
        {
            samples.Samples.CopyTo(
                new Span<float>((void*)slot.SourceInfo.PMappedData, samples.SampleCount));
            *(uint*)slot.ActiveCountInfo.PMappedData = 0;

            ByteSize sourceBytes = ByteSize.Of<float>(samples.SampleCount);
            VkResult sourceFlush = _allocator.FlushAllocation(
                slot.SourceAllocation, ByteSize.Zero, sourceBytes);
            VkResult countFlush = _allocator.FlushAllocation(
                slot.ActiveCountAllocation, ByteSize.Zero, ByteSize.Of<uint>());
            if (sourceFlush != VkResult.Success || countFlush != VkResult.Success)
                throw new InvalidOperationException(
                    $"VMA flush failed: source={sourceFlush}, active={countFlush}.");

            Span<VkBufferMemoryBarrier> hostWrites = stackalloc VkBufferMemoryBarrier[2];
            hostWrites[0] = new VkBufferMemoryBarrier
            {
                SrcAccessMask = VkAccessFlags.HostWriteBit,
                DstAccessMask = VkAccessFlags.ShaderReadBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = slot.SourceBuffer,
                Offset = ByteSize.Zero,
                Size = sourceBytes
            };
            hostWrites[1] = new VkBufferMemoryBarrier
            {
                SrcAccessMask = VkAccessFlags.HostWriteBit,
                DstAccessMask = VkAccessFlags.ShaderReadBit | VkAccessFlags.ShaderWriteBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = slot.ActiveCountBuffer,
                Offset = ByteSize.Zero,
                Size = ByteSize.Of<uint>()
            };

            commandBuffer.PipelineBarrier(
                VkPipelineStageFlags.HostBit,
                VkPipelineStageFlags.ComputeShaderBit,
                VkDependencyFlags.None,
                [],
                hostWrites,
                []);

            commandBuffer.BindPipeline(VkPipelineBindPoint.Compute, _pipeline);
            Span<VkDescriptorSet> descriptorSets = stackalloc VkDescriptorSet[1]
            {
                slot.DescriptorSet
            };
            commandBuffer.BindDescriptorSets(
                VkPipelineBindPoint.Compute,
                _pipelineLayout,
                0,
                descriptorSets,
                Span<ByteSize32>.Empty);

            Span<uint> constants = stackalloc uint[2]
            {
                (uint)samples.ChunkCells,
                (uint)samples.PointsPerAxis
            };
            commandBuffer.PushConstants(
                _pipelineLayout,
                VkShaderStageFlags.ComputeBit,
                0,
                MemoryMarshal.AsBytes(constants));

            int cellCount = samples.ChunkCells * samples.ChunkCells * samples.ChunkCells;
            commandBuffer.Dispatch(
                (cellCount + WorkgroupSize - 1) / WorkgroupSize,
                1,
                1);

            Span<VkBufferMemoryBarrier> computeWrites = stackalloc VkBufferMemoryBarrier[2];
            computeWrites[0] = new VkBufferMemoryBarrier
            {
                SrcAccessMask = VkAccessFlags.ShaderWriteBit,
                DstAccessMask = VkAccessFlags.HostReadBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = slot.CaseBuffer,
                Offset = ByteSize.Zero,
                Size = ByteSize.Of<uint>(cellCount)
            };
            computeWrites[1] = new VkBufferMemoryBarrier
            {
                SrcAccessMask = VkAccessFlags.ShaderWriteBit,
                DstAccessMask = VkAccessFlags.HostReadBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = slot.ActiveCountBuffer,
                Offset = ByteSize.Zero,
                Size = ByteSize.Of<uint>()
            };

            commandBuffer.PipelineBarrier(
                VkPipelineStageFlags.ComputeShaderBit,
                VkPipelineStageFlags.HostBit,
                VkDependencyFlags.None,
                [],
                computeWrites,
                []);

            slot.PendingSamples = samples;
        }
        catch
        {
            samples.Dispose();
            throw;
        }
    }

    private void CreateDescriptorLayout()
    {
        Span<VkDescriptorSetLayoutBinding> bindings = stackalloc VkDescriptorSetLayoutBinding[3];
        for (int i = 0; i < bindings.Length; i++)
        {
            bindings[i] = new VkDescriptorSetLayoutBinding
            {
                Binding = i,
                DescriptorType = VkDescriptorType.StorageBuffer,
                DescriptorCount = 1,
                StageFlags = VkShaderStageFlags.ComputeBit
            };
        }

        DescriptorSetLayoutEx.CreateInfo createInfo = new()
        {
            Bindings = bindings
        };
        _descriptorSetLayout = _device.CreateDescriptorSetLayout(createInfo, null);
    }

    private void CreateDescriptorPool()
    {
        Span<VkDescriptorPoolSize> sizes = stackalloc VkDescriptorPoolSize[1];
        sizes[0] = new VkDescriptorPoolSize
        {
            Type = VkDescriptorType.StorageBuffer,
            DescriptorCount = FrameSlots * 3
        };

        DescriptorPoolEx.CreateInfo createInfo = new()
        {
            MaxSets = FrameSlots,
            PoolSizes = sizes
        };
        _descriptorPool = _device.CreateDescriptorPool(createInfo, null);
    }

    private void CreatePipelineLayout()
    {
        Span<VkDescriptorSetLayout> layouts = stackalloc VkDescriptorSetLayout[1]
        {
            _descriptorSetLayout!.Handle
        };
        Span<VkPushConstantRange> pushConstants = stackalloc VkPushConstantRange[1]
        {
            new()
            {
                StageFlags = VkShaderStageFlags.ComputeBit,
                Offset = (ByteSize32)0,
                Size = (ByteSize32)(sizeof(uint) * 2)
            }
        };
        _pipelineLayout = _device.CreatePipelineLayout(layouts, pushConstants, null);
    }

    private void CreatePipeline()
    {
        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();
        using var spirv = compiler.Compile(
            ComputeShader,
            ShaderKind.ComputeShader,
            "terrain-sdf-classify"u8,
            "main"u8,
            options);

        VkShaderModule shaderModule = ShaderModuleExtensions.FromSpirv(
            _device,
            new ReadOnlySpan<byte>(spirv.GetBytes(), (int)spirv.GetLength()),
            null);
        try
        {
            _pipeline = _device.CreateComputePipeline(
                VkPipelineCache.NullHandle,
                new VkComputePipelineCreateInfo
                {
                    Stage = Presets.ShaderStage.Compute(shaderModule),
                    Layout = _pipelineLayout,
                    BasePipelineIndex = -1
                },
                null);
        }
        finally
        {
            _device.DestroyShaderModule(shaderModule, null);
        }
    }

    private void CreateSlotBuffers(Slot slot)
    {
        CreateMappedBuffer(
            ByteSize.Of<float>(MaximumSampleCount),
            VmaAllocationCreateFlags.HostAccessSequentialWriteBit,
            out slot.SourceBuffer,
            out slot.SourceAllocation,
            out slot.SourceInfo);

        CreateMappedBuffer(
            ByteSize.Of<uint>(MaximumCellCount),
            VmaAllocationCreateFlags.HostAccessRandomBit,
            out slot.CaseBuffer,
            out slot.CaseAllocation,
            out slot.CaseInfo);

        CreateMappedBuffer(
            ByteSize.Of<uint>(),
            VmaAllocationCreateFlags.HostAccessRandomBit,
            out slot.ActiveCountBuffer,
            out slot.ActiveCountAllocation,
            out slot.ActiveCountInfo);
    }

    private void CreateMappedBuffer(
        ByteSize size,
        VmaAllocationCreateFlags access,
        out VkBuffer buffer,
        out VmaAllocation allocation,
        out VmaAllocationInfo allocationInfo)
    {
        VkResult result = _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = size,
                Usage = VkBufferUsageFlags.StorageBufferBit
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = access | VmaAllocationCreateFlags.MappedBit
            },
            out buffer,
            out allocation,
            out allocationInfo);

        if (result != VkResult.Success)
            throw new InvalidOperationException(
                $"VMA terrain compute buffer allocation failed: {result}.");
        if (allocationInfo.PMappedData.IsNull())
        {
            _allocator.DestroyBuffer(buffer, allocation);
            buffer = default;
            allocation = default;
            throw new InvalidOperationException(
                "VMA returned a non-mapped terrain compute allocation.");
        }
    }

    private void UpdateSlotDescriptors(Slot slot)
    {
        Span<VkDescriptorBufferInfo> buffers = stackalloc VkDescriptorBufferInfo[3]
        {
            new()
            {
                Buffer = slot.SourceBuffer,
                Offset = ByteSize.Zero,
                Range = ByteSize.Of<float>(MaximumSampleCount)
            },
            new()
            {
                Buffer = slot.CaseBuffer,
                Offset = ByteSize.Zero,
                Range = ByteSize.Of<uint>(MaximumCellCount)
            },
            new()
            {
                Buffer = slot.ActiveCountBuffer,
                Offset = ByteSize.Zero,
                Range = ByteSize.Of<uint>()
            }
        };

        Span<VkWriteDescriptorSet> writes = stackalloc VkWriteDescriptorSet[3];
        fixed (VkDescriptorBufferInfo* bufferInfoPointer = buffers)
        {
            for (int i = 0; i < writes.Length; i++)
            {
                writes[i] = new VkWriteDescriptorSet
                {
                    DstSet = slot.DescriptorSet,
                    DstBinding = i,
                    DescriptorCount = 1,
                    DescriptorType = VkDescriptorType.StorageBuffer,
                    BufferInfo = bufferInfoPointer + i
                };
            }

            _device.UpdateDescriptorSets(writes, []);
        }
    }

    private static ReadOnlySpan<byte> ComputeShader =>
        """
        #version 450

        layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

        layout(set = 0, binding = 0, std430) readonly buffer SourceSamples
        {
            float density[];
        };

        layout(set = 0, binding = 1, std430) writeonly buffer CellCases
        {
            uint caseCodes[];
        };

        layout(set = 0, binding = 2, std430) buffer ActiveCellCounter
        {
            uint activeCellCount;
        };

        layout(push_constant) uniform ClassifyPush
        {
            uint cells;
            uint points;
        } params;

        void main()
        {
            uint index = gl_GlobalInvocationID.x;
            uint cellCount = params.cells * params.cells * params.cells;
            if (index >= cellCount)
                return;

            uint x = index % params.cells;
            uint y = (index / params.cells) % params.cells;
            uint z = index / (params.cells * params.cells);
            uint rowStride = params.points;
            uint sliceStride = params.points * params.points;
            uint baseIndex =
                (x + 1u) +
                (y + 1u) * rowStride +
                (z + 1u) * sliceStride;

            uint caseCode = 0u;
            for (uint corner = 0u; corner < 8u; corner++)
            {
                uint sampleIndex =
                    baseIndex +
                    (corner & 1u) +
                    ((corner >> 1u) & 1u) * rowStride +
                    ((corner >> 2u) & 1u) * sliceStride;

                if (density[sampleIndex] < 0.0)
                    caseCode |= 1u << corner;
            }

            caseCodes[index] = caseCode;
            if (caseCode != 0u && caseCode != 255u)
                atomicAdd(activeCellCount, 1u);
        }
        """u8;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        while (_pending.TryDequeue(out TerrainGpuSourceSampleBlock? samples))
            samples.Dispose();

        _descriptorPool?.Dispose();
        _descriptorPool = null;

        foreach (Slot slot in _slots)
        {
            slot.PendingSamples?.Dispose();
            slot.PendingSamples = null;
            if (!slot.SourceBuffer.IsNull())
                _allocator.DestroyBuffer(slot.SourceBuffer, slot.SourceAllocation);
            if (!slot.CaseBuffer.IsNull())
                _allocator.DestroyBuffer(slot.CaseBuffer, slot.CaseAllocation);
            if (!slot.ActiveCountBuffer.IsNull())
                _allocator.DestroyBuffer(slot.ActiveCountBuffer, slot.ActiveCountAllocation);
        }

        if (!_pipeline.IsNull())
            _device.DestroyPipeline(_pipeline, null);
        if (!_pipelineLayout.IsNull())
            _device.DestroyPipelineLayout(_pipelineLayout, null);
        _descriptorSetLayout?.Dispose();
        _descriptorSetLayout = null;
    }
}
