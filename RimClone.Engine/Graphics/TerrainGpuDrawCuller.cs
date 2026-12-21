using System.Numerics;
using System.Runtime.InteropServices;

using Brutal;
using Brutal.ShaderCApi;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;

namespace RimClone.Engine.Graphics;

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal readonly struct TerrainGpuDrawItem
{
    public readonly Vector4 BoundsMin;
    public readonly Vector4 BoundsMax;
    public readonly uint IndexCount;
    public readonly uint FirstIndex;
    public readonly int VertexOffset;
    public readonly uint FirstInstance;

    public TerrainGpuDrawItem(
        Vector3 boundsMin,
        Vector3 boundsMax,
        uint indexCount,
        uint firstIndex,
        int vertexOffset)
    {
        BoundsMin = new Vector4(boundsMin, 0f);
        BoundsMax = new Vector4(boundsMax, 0f);
        IndexCount = indexCount;
        FirstIndex = firstIndex;
        VertexOffset = vertexOffset;
        FirstInstance = 0;
    }
}

/// <summary>
/// GPU frustum culling and multi-draw indexed command generation.
/// Each group shares one vertex buffer, one index buffer and one index format.
/// </summary>
internal sealed unsafe class TerrainGpuDrawCuller : IDisposable
{
    private const int WorkgroupSize = 64;
    private const int DescriptorPageCapacity = 256;
    private const int PushConstantBytes = 128;

    internal sealed class DescriptorPage
    {
        public DescriptorPoolEx Pool { get; }
        public int LiveSets { get; set; }

        public DescriptorPage(DescriptorPoolEx pool) => Pool = pool;
    }

    internal sealed class DrawGroup
    {
        internal TerrainGpuBufferArena.BufferSlice ItemsSlice { get; }
        public TerrainGpuBufferArena.BufferSlice IndirectSlice { get; }
        public TerrainGpuBufferArena.Segment VertexSegment { get; }
        public TerrainGpuBufferArena.Segment IndexSegment { get; }
        public bool Uses16BitIndices { get; }
        public int DrawCount { get; }
        internal VkDescriptorSet DescriptorSet { get; }
        internal DescriptorPage Page { get; }

        public long LastUsedSerial0 { get; private set; }
        public long LastUsedSerial1 { get; private set; }

        internal DrawGroup(
            TerrainGpuBufferArena.BufferSlice itemsSlice,
            TerrainGpuBufferArena.BufferSlice indirectSlice,
            TerrainGpuBufferArena.Segment vertexSegment,
            TerrainGpuBufferArena.Segment indexSegment,
            bool uses16BitIndices,
            int drawCount,
            VkDescriptorSet descriptorSet,
            DescriptorPage page)
        {
            ItemsSlice = itemsSlice;
            IndirectSlice = indirectSlice;
            VertexSegment = vertexSegment;
            IndexSegment = indexSegment;
            Uses16BitIndices = uses16BitIndices;
            DrawCount = drawCount;
            DescriptorSet = descriptorSet;
            Page = page;
        }

        public void MarkUsed(int frameIndex, long serial)
        {
            if (frameIndex == 0)
                LastUsedSerial0 = serial;
            else
                LastUsedSerial1 = serial;
        }
    }

    private readonly DeviceEx _device;
    private readonly TerrainGpuBufferArena _arena;
    private readonly int _maxDrawCount;
    private readonly List<DescriptorPage> _pages = new(2);
    private readonly HashSet<DrawGroup> _groups = new();

    private DescriptorSetLayoutEx? _descriptorSetLayout;
    private VkPipelineLayout _pipelineLayout;
    private VkPipeline _pipeline;
    private bool _disposed;

    public int MaxDrawCount => _maxDrawCount;
    public bool IsAvailable => !_disposed && !_pipeline.IsNull();

    public TerrainGpuDrawCuller(
        DeviceEx device,
        TerrainGpuBufferArena arena,
        int maxDrawCount)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(arena);
        if (System.Runtime.CompilerServices.Unsafe.SizeOf<TerrainGpuDrawItem>() != 48)
            throw new InvalidOperationException("Terrain GPU draw-item storage layout must be 48 bytes.");
        if (maxDrawCount < 2)
            throw new ArgumentOutOfRangeException(nameof(maxDrawCount));

        _device = device;
        _arena = arena;
        _maxDrawCount = maxDrawCount;

        try
        {
            CreateDescriptorLayout();
            CreatePipelineLayout();
            CreatePipeline();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public DrawGroup CreateGroup(
        TerrainGpuBufferArena.Segment vertexSegment,
        TerrainGpuBufferArena.Segment indexSegment,
        bool uses16BitIndices,
        ReadOnlySpan<TerrainGpuDrawItem> items)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(vertexSegment);
        ArgumentNullException.ThrowIfNull(indexSegment);
        if (items.IsEmpty || items.Length > _maxDrawCount)
            throw new ArgumentOutOfRangeException(nameof(items));

        TerrainGpuBufferArena.BufferSlice itemsSlice = default;
        TerrainGpuBufferArena.BufferSlice indirectSlice = default;
        DescriptorPage? page = null;
        VkDescriptorSet descriptorSet = default;

        try
        {
            itemsSlice = _arena.UploadStorage(items);
            indirectSlice = _arena.AllocateStorage(
                ByteSize.Of<uint>(checked(items.Length * 5)));

            page = GetDescriptorPage();
            descriptorSet = _device.AllocateDescriptorSet(
                page.Pool, _descriptorSetLayout!);
            page.LiveSets++;

            UpdateDescriptorSet(descriptorSet, itemsSlice, indirectSlice);

            var group = new DrawGroup(
                itemsSlice,
                indirectSlice,
                vertexSegment,
                indexSegment,
                uses16BitIndices,
                items.Length,
                descriptorSet,
                page);
            _groups.Add(group);
            return group;
        }
        catch
        {
            if (!descriptorSet.IsNull() && page is not null)
            {
                Span<VkDescriptorSet> sets = stackalloc VkDescriptorSet[1] { descriptorSet };
                _device.FreeDescriptorSets(page.Pool, sets);
                page.LiveSets--;
            }

            if (indirectSlice.Segment is not null)
                _arena.Free(indirectSlice);
            if (itemsSlice.Segment is not null)
                _arena.Free(itemsSlice);
            throw;
        }
    }

    public void ReleaseGroup(DrawGroup group)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (!_groups.Remove(group))
            return;

        Span<VkDescriptorSet> sets = stackalloc VkDescriptorSet[1]
        {
            group.DescriptorSet
        };
        _device.FreeDescriptorSets(group.Page.Pool, sets);
        group.Page.LiveSets--;

        _arena.Free(group.IndirectSlice);
        _arena.Free(group.ItemsSlice);
    }

    /// <summary>
    /// Called after upload barriers and before the terrain render pass.
    /// Writes one VkDrawIndexedIndirectCommand per chunk; invisible chunks get
    /// indexCount=0. No visibility readback is performed.
    /// </summary>
    public int Record(
        CommandBuffer commandBuffer,
        IReadOnlyList<DrawGroup> groups,
        ReadOnlySpan<Vector4> frustumPlanes,
        Vector3 cameraTarget,
        float expansionMeters,
        bool enableCulling)
    {
        if (_disposed || groups.Count == 0)
            return 0;
        if (frustumPlanes.Length < 6)
            throw new ArgumentException("Six frustum planes are required.", nameof(frustumPlanes));

        commandBuffer.BindPipeline(VkPipelineBindPoint.Compute, _pipeline);

        Span<uint> constants = stackalloc uint[32];
        for (int i = 0; i < 6; i++)
            WriteVector4(constants, i * 4, frustumPlanes[i]);

        WriteVector4(
            constants,
            24,
            new Vector4(cameraTarget, MathF.Max(0f, expansionMeters)));
        constants[28] = 0;
        constants[29] = enableCulling ? 1u : 0u;
        constants[30] = 0;
        constants[31] = 0;

        int dispatched = 0;
        foreach (DrawGroup group in groups)
        {
            constants[28] = checked((uint)group.DrawCount);

            Span<VkDescriptorSet> sets = stackalloc VkDescriptorSet[1]
            {
                group.DescriptorSet
            };
            commandBuffer.BindDescriptorSets(
                VkPipelineBindPoint.Compute,
                _pipelineLayout,
                0,
                sets,
                Span<ByteSize32>.Empty);
            commandBuffer.PushConstants(
                _pipelineLayout,
                VkShaderStageFlags.ComputeBit,
                0,
                MemoryMarshal.AsBytes(constants));
            commandBuffer.Dispatch(
                (group.DrawCount + WorkgroupSize - 1) / WorkgroupSize,
                1,
                1);
            dispatched++;
        }

        VkMemoryBarrier barrier = new()
        {
            SrcAccessMask = VkAccessFlags.ShaderWriteBit,
            DstAccessMask = VkAccessFlags.IndirectCommandReadBit
        };
        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.ComputeShaderBit,
            VkPipelineStageFlags.DrawIndirectBit,
            VkDependencyFlags.None,
            [barrier],
            [],
            []);

        return dispatched;
    }

    private static void WriteVector4(Span<uint> destination, int offset, Vector4 value)
    {
        destination[offset] = BitConverter.SingleToUInt32Bits(value.X);
        destination[offset + 1] = BitConverter.SingleToUInt32Bits(value.Y);
        destination[offset + 2] = BitConverter.SingleToUInt32Bits(value.Z);
        destination[offset + 3] = BitConverter.SingleToUInt32Bits(value.W);
    }

    private DescriptorPage GetDescriptorPage()
    {
        DescriptorPage? page = _pages.Count == 0 ? null : _pages[^1];
        if (page is null || page.LiveSets >= DescriptorPageCapacity)
        {
            page = new DescriptorPage(CreateDescriptorPool());
            _pages.Add(page);
        }

        return page;
    }

    private DescriptorPoolEx CreateDescriptorPool()
    {
        Span<VkDescriptorPoolSize> sizes = stackalloc VkDescriptorPoolSize[1]
        {
            new()
            {
                Type = VkDescriptorType.StorageBuffer,
                DescriptorCount = DescriptorPageCapacity * 2
            }
        };
        return _device.CreateDescriptorPool(
            new DescriptorPoolEx.CreateInfo
            {
                MaxSets = DescriptorPageCapacity,
                Flags = VkDescriptorPoolCreateFlags.FreeDescriptorSetBit,
                PoolSizes = sizes
            },
            null);
    }

    private void CreateDescriptorLayout()
    {
        Span<VkDescriptorSetLayoutBinding> bindings =
            stackalloc VkDescriptorSetLayoutBinding[2];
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

        _descriptorSetLayout = _device.CreateDescriptorSetLayout(
            new DescriptorSetLayoutEx.CreateInfo { Bindings = bindings },
            null);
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
                Size = (ByteSize32)PushConstantBytes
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
            "terrain-gpu-draw-cull"u8,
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

    private void UpdateDescriptorSet(
        VkDescriptorSet descriptorSet,
        TerrainGpuBufferArena.BufferSlice itemsSlice,
        TerrainGpuBufferArena.BufferSlice indirectSlice)
    {
        Span<VkDescriptorBufferInfo> buffers = stackalloc VkDescriptorBufferInfo[2]
        {
            ToDescriptor(itemsSlice),
            ToDescriptor(indirectSlice)
        };
        Span<VkWriteDescriptorSet> writes = stackalloc VkWriteDescriptorSet[2];
        fixed (VkDescriptorBufferInfo* bufferInfoPointer = buffers)
        {
            for (int i = 0; i < writes.Length; i++)
            {
                writes[i] = new VkWriteDescriptorSet
                {
                    DstSet = descriptorSet,
                    DstBinding = i,
                    DescriptorCount = 1,
                    DescriptorType = VkDescriptorType.StorageBuffer,
                    BufferInfo = bufferInfoPointer + i
                };
            }

            _device.UpdateDescriptorSets(writes, []);
        }
    }

    private static VkDescriptorBufferInfo ToDescriptor(
        TerrainGpuBufferArena.BufferSlice slice) =>
        new()
        {
            Buffer = slice.Buffer,
            Offset = slice.Offset64,
            Range = new ByteSize64((ulong)slice.DataSize.Bytes)
        };

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        foreach (DrawGroup group in _groups)
        {
            Span<VkDescriptorSet> sets = stackalloc VkDescriptorSet[1]
            {
                group.DescriptorSet
            };
            _device.FreeDescriptorSets(group.Page.Pool, sets);
            _arena.Free(group.IndirectSlice);
            _arena.Free(group.ItemsSlice);
        }
        _groups.Clear();

        foreach (DescriptorPage page in _pages)
            page.Pool.Dispose();
        _pages.Clear();

        if (!_pipeline.IsNull())
            _device.DestroyPipeline(_pipeline, null);
        if (!_pipelineLayout.IsNull())
            _device.DestroyPipelineLayout(_pipelineLayout, null);
        _descriptorSetLayout?.Dispose();
        _descriptorSetLayout = null;
    }

    private static ReadOnlySpan<byte> ComputeShader =>
        """
        #version 450
        layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

        struct DrawItem
        {
            vec4 boundsMin;
            vec4 boundsMax;
            uint indexCount;
            uint firstIndex;
            int vertexOffset;
            uint firstInstance;
        };

        layout(set = 0, binding = 0, std430) readonly buffer DrawItems
        {
            DrawItem items[];
        };

        layout(set = 0, binding = 1, std430) writeonly buffer IndirectCommands
        {
            uint commands[];
        };

        layout(push_constant) uniform CullPush
        {
            vec4 frustumPlanes[6];
            vec4 cameraTargetExpansion;
            uint drawCount;
            uint cullingEnabled;
            uint padding0;
            uint padding1;
        } params;

        bool visible(DrawItem item)
        {
            vec3 center = (item.boundsMin.xyz + item.boundsMax.xyz) * 0.5 -
                params.cameraTargetExpansion.xyz;
            vec3 extent = (item.boundsMax.xyz - item.boundsMin.xyz) * 0.5 +
                vec3(params.cameraTargetExpansion.w);

            for (int i = 0; i < 6; i++)
            {
                vec4 plane = params.frustumPlanes[i];
                float maximum = dot(plane.xyz, center) + plane.w +
                    dot(abs(plane.xyz), extent);
                if (maximum < 0.0)
                    return false;
            }
            return true;
        }

        void main()
        {
            uint index = gl_GlobalInvocationID.x;
            if (index >= params.drawCount)
                return;

            DrawItem item = items[index];
            bool draw = params.cullingEnabled == 0u || visible(item);
            uint outputOffset = index * 5u;
            commands[outputOffset + 0u] = draw ? item.indexCount : 0u;
            commands[outputOffset + 1u] = 1u;
            commands[outputOffset + 2u] = item.firstIndex;
            commands[outputOffset + 3u] = uint(item.vertexOffset);
            commands[outputOffset + 4u] = item.firstInstance;
        }
        """u8;
}
