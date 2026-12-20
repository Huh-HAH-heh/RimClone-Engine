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

internal sealed unsafe partial class VulkanTerrainRenderer
{
    private const int MeshletCullWorkgroupSize = 64;
    private const int MaxMeshletCullDescriptorSets = 8192;

    private int _meshletCullDiagnosticFrames;
    private DescriptorSetLayoutEx? _meshletCullSetLayout;
    private DescriptorPoolEx? _meshletCullDescriptorPool;
    private VkPipelineLayout _meshletCullPipelineLayout;
    private VkPipeline _meshletCullPipeline;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct MeshletIndirectCommand
    {
        public uint IndexCount;
        public uint InstanceCount;
        public uint FirstIndex;
        public int VertexOffset;
        public uint FirstInstance;
    }

    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct MeshletCullPushConstants
    {
        [FieldOffset(0)] public Vector4 NearPlane;
        [FieldOffset(16)] public Vector4 FarPlane;
        [FieldOffset(32)] public Vector4 LeftPlane;
        [FieldOffset(48)] public Vector4 RightPlane;
        [FieldOffset(64)] public Vector4 BottomPlane;
        [FieldOffset(80)] public Vector4 TopPlane;
        [FieldOffset(96)] public Vector4 CameraTargetExpansion;
        [FieldOffset(112)] public uint MeshletCount;
        [FieldOffset(116)] private uint _padding0;
        [FieldOffset(120)] private uint _padding1;
        [FieldOffset(124)] private uint _padding2;
    }

    private sealed class GpuMeshletResources
    {
        public VkBuffer IndexBuffer { get; }
        public VmaAllocation IndexAllocation { get; }
        public VkBuffer BoundsBuffer { get; }
        public VmaAllocation BoundsAllocation { get; }
        public VkBuffer IndirectBuffer { get; }
        public VmaAllocation IndirectAllocation { get; }
        public VkDescriptorSet DescriptorSet { get; }
        public int MeshletCount { get; }

        public GpuMeshletResources(
            VkBuffer indexBuffer,
            VmaAllocation indexAllocation,
            VkBuffer boundsBuffer,
            VmaAllocation boundsAllocation,
            VkBuffer indirectBuffer,
            VmaAllocation indirectAllocation,
            VkDescriptorSet descriptorSet,
            int meshletCount)
        {
            IndexBuffer = indexBuffer;
            IndexAllocation = indexAllocation;
            BoundsBuffer = boundsBuffer;
            BoundsAllocation = boundsAllocation;
            IndirectBuffer = indirectBuffer;
            IndirectAllocation = indirectAllocation;
            DescriptorSet = descriptorSet;
            MeshletCount = meshletCount;
        }
    }

    private void InitializeMeshletGpuCulling()
    {
        Span<VkDescriptorSetLayoutBinding> bindings = stackalloc VkDescriptorSetLayoutBinding[2];
        bindings[0] = new VkDescriptorSetLayoutBinding
        {
            Binding = 0,
            DescriptorType = VkDescriptorType.StorageBuffer,
            DescriptorCount = 1,
            StageFlags = VkShaderStageFlags.ComputeBit
        };
        bindings[1] = new VkDescriptorSetLayoutBinding
        {
            Binding = 1,
            DescriptorType = VkDescriptorType.StorageBuffer,
            DescriptorCount = 1,
            StageFlags = VkShaderStageFlags.ComputeBit
        };

        _meshletCullSetLayout = _device.CreateDescriptorSetLayout(
            new DescriptorSetLayoutEx.CreateInfo { Bindings = bindings },
            null);

        Span<VkDescriptorPoolSize> poolSizes = stackalloc VkDescriptorPoolSize[1];
        poolSizes[0] = new VkDescriptorPoolSize
        {
            Type = VkDescriptorType.StorageBuffer,
            DescriptorCount = MaxMeshletCullDescriptorSets * 2
        };
        _meshletCullDescriptorPool = _device.CreateDescriptorPool(
            new DescriptorPoolEx.CreateInfo
            {
                MaxSets = MaxMeshletCullDescriptorSets,
                Flags = VkDescriptorPoolCreateFlags.FreeDescriptorSetBit,
                PoolSizes = poolSizes
            },
            null);

        Span<VkDescriptorSetLayout> layouts = stackalloc VkDescriptorSetLayout[1];
        layouts[0] = _meshletCullSetLayout.Handle;
        Span<VkPushConstantRange> pushRanges = stackalloc VkPushConstantRange[1];
        pushRanges[0] = new VkPushConstantRange
        {
            StageFlags = VkShaderStageFlags.ComputeBit,
            Offset = (ByteSize32)0,
            Size = (ByteSize32)128
        };
        _meshletCullPipelineLayout = _device.CreatePipelineLayout(layouts, pushRanges, null);

        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();
        using var spirv = compiler.Compile(
            """
            #version 450

            layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

            layout(set = 0, binding = 0, std430) readonly buffer MeshletBoundsBuffer
            {
                vec4 centerRadius[];
            } boundsBuffer;

            struct DrawIndexedCommand
            {
                uint indexCount;
                uint instanceCount;
                uint firstIndex;
                int vertexOffset;
                uint firstInstance;
            };

            layout(set = 0, binding = 1, std430) buffer IndirectCommandBuffer
            {
                DrawIndexedCommand commands[];
            } commandBuffer;

            layout(push_constant) uniform CullPushConstants
            {
                vec4 planes[6];
                vec4 cameraTargetExpansion;
                uint meshletCount;
                uint padding0;
                uint padding1;
                uint padding2;
            } pc;

            void main()
            {
                uint index = gl_GlobalInvocationID.x;
                if (index >= pc.meshletCount)
                    return;

                vec4 sphere = boundsBuffer.centerRadius[index];
                vec3 relativeCenter = sphere.xyz - pc.cameraTargetExpansion.xyz;
                float radius = max(0.0, sphere.w + pc.cameraTargetExpansion.w);
                bool visible = true;

                for (int planeIndex = 0; planeIndex < 6; planeIndex++)
                {
                    vec4 plane = pc.planes[planeIndex];
                    float supportRadius = radius * length(plane.xyz);
                    float signedDistance =
                        dot(plane.xyz, relativeCenter) + plane.w + supportRadius;
                    if (signedDistance < 0.0)
                    {
                        visible = false;
                        break;
                    }
                }

                commandBuffer.commands[index].instanceCount = visible ? 1u : 0u;
            }
            """u8,
            ShaderKind.ComputeShader,
            "terrain-meshlet-cull"u8,
            "main"u8,
            options);

        VkShaderModule module = ShaderModuleExtensions.FromSpirv(
            _device,
            new ReadOnlySpan<byte>(spirv.GetBytes(), (int)spirv.GetLength()),
            null);
        using var stages = new ShaderStages(
            _device,
            [Presets.ShaderStage.Compute(module)],
            null);

        _meshletCullPipeline = _device.CreateComputePipeline(
            VkPipelineCache.NullHandle,
            new VkComputePipelineCreateInfo
            {
                Stage = stages.Slice(0)[0],
                Layout = _meshletCullPipelineLayout,
                BasePipelineIndex = -1
            },
            null);

        TerrainDiagnostics.Gpu(
            $"MESHLET_GPU_CULL_READY workgroup={MeshletCullWorkgroupSize} " +
            $"descriptorSets={MaxMeshletCullDescriptorSets}");
    }

    private GpuMeshletResources? CreateMeshletGpuResources(TerrainGpuMeshData mesh)
    {
        if (_meshletCullSetLayout is null ||
            _meshletCullDescriptorPool is null ||
            mesh.Meshlets.Length == 0 ||
            mesh.MeshletIndices.Length == 0)
            return null;

        VkBuffer indexBuffer = default;
        VmaAllocation indexAllocation = default;
        VkBuffer boundsBuffer = default;
        VmaAllocation boundsAllocation = default;
        VkBuffer indirectBuffer = default;
        VmaAllocation indirectAllocation = default;
        VkDescriptorSet descriptorSet = default;
        bool descriptorAllocated = false;

        try
        {
            var bounds = new Vector4[mesh.Meshlets.Length];
            var commands = new MeshletIndirectCommand[mesh.Meshlets.Length];
            for (int i = 0; i < mesh.Meshlets.Length; i++)
            {
                TerrainMeshletBounds source = mesh.Meshlets[i];
                bounds[i] = new Vector4(
                    source.Center.X,
                    source.Center.Y,
                    source.Center.Z,
                    source.Radius);
                commands[i] = new MeshletIndirectCommand
                {
                    IndexCount = checked((uint)source.IndexCount),
                    InstanceCount = 1,
                    FirstIndex = checked((uint)source.FirstIndex),
                    VertexOffset = 0,
                    FirstInstance = 0
                };
            }

            CreateMappedBuffer(
                mesh.MeshletIndices,
                VkBufferUsageFlags.IndexBufferBit,
                out indexBuffer,
                out indexAllocation);
            CreateMappedBuffer(
                bounds,
                VkBufferUsageFlags.StorageBufferBit,
                out boundsBuffer,
                out boundsAllocation);
            CreateMappedBuffer(
                commands,
                VkBufferUsageFlags.StorageBufferBit | VkBufferUsageFlags.IndirectBufferBit,
                out indirectBuffer,
                out indirectAllocation);

            descriptorSet = _device.AllocateDescriptorSet(
                _meshletCullDescriptorPool,
                _meshletCullSetLayout);
            descriptorAllocated = true;

            Span<VkDescriptorBufferInfo> bufferInfos = stackalloc VkDescriptorBufferInfo[2];
            bufferInfos[0] = new VkDescriptorBufferInfo
            {
                Buffer = boundsBuffer,
                Offset = new ByteSize64(0),
                Range = ByteSize.Of(bounds)
            };
            bufferInfos[1] = new VkDescriptorBufferInfo
            {
                Buffer = indirectBuffer,
                Offset = new ByteSize64(0),
                Range = ByteSize.Of(commands)
            };

            Span<VkWriteDescriptorSet> writes = stackalloc VkWriteDescriptorSet[2];
            fixed (VkDescriptorBufferInfo* pInfos = bufferInfos)
            fixed (VkWriteDescriptorSet* pWrites = writes)
            {
                pWrites[0] = new VkWriteDescriptorSet
                {
                    DstSet = descriptorSet,
                    DstBinding = 0,
                    DescriptorCount = 1,
                    DescriptorType = VkDescriptorType.StorageBuffer,
                    BufferInfo = &pInfos[0]
                };
                pWrites[1] = new VkWriteDescriptorSet
                {
                    DstSet = descriptorSet,
                    DstBinding = 1,
                    DescriptorCount = 1,
                    DescriptorType = VkDescriptorType.StorageBuffer,
                    BufferInfo = &pInfos[1]
                };
                _device.PInvoke.vkUpdateDescriptorSets.Invoke(
                    _device.Handle, 2, pWrites, 0, null);
            }

            return new GpuMeshletResources(
                indexBuffer,
                indexAllocation,
                boundsBuffer,
                boundsAllocation,
                indirectBuffer,
                indirectAllocation,
                descriptorSet,
                mesh.Meshlets.Length);
        }
        catch (Exception exception)
        {
            if (descriptorAllocated && _meshletCullDescriptorPool is not null)
                FreeMeshletDescriptorSet(descriptorSet);

            if (!indexBuffer.IsNull())
                _allocator.DestroyBuffer(indexBuffer, indexAllocation);
            if (!boundsBuffer.IsNull())
                _allocator.DestroyBuffer(boundsBuffer, boundsAllocation);
            if (!indirectBuffer.IsNull())
                _allocator.DestroyBuffer(indirectBuffer, indirectAllocation);

            TerrainDiagnostics.Gpu(
                $"MESHLET_GPU_CULL_FALLBACK reason={exception.GetType().Name} " +
                $"message={exception.Message}");
            return null;
        }
    }

    private void CreateMappedBuffer<T>(
        T[] data,
        VkBufferUsageFlags usage,
        out VkBuffer buffer,
        out VmaAllocation allocation)
        where T : unmanaged
    {
        ByteSize size = ByteSize.Of(data);
        VkResult result = _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = size,
                Usage = usage
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit |
                        VmaAllocationCreateFlags.MappedBit
            },
            out buffer,
            out allocation,
            out VmaAllocationInfo allocationInfo);

        if (result != VkResult.Success)
            throw new InvalidOperationException($"VMA meshlet buffer allocation failed: {result}.");

        if (allocationInfo.PMappedData == null)
            throw new InvalidOperationException("VMA returned an unmapped meshlet buffer.");

        data.AsSpan().CopyTo(new Span<T>((void*)allocationInfo.PMappedData, data.Length));
        _allocator.FlushAllocation(allocation, ByteSize.Zero, size);
    }

    private void FreeMeshletDescriptorSet(VkDescriptorSet descriptorSet)
    {
        if (_meshletCullDescriptorPool is null || descriptorSet.IsNull())
            return;

        _device.FreeDescriptorSet(_meshletCullDescriptorPool, descriptorSet);
    }

    private void DestroyMeshletGpuResources(GpuMeshletResources? resources)
    {
        if (resources is null)
            return;

        FreeMeshletDescriptorSet(resources.DescriptorSet);
        _allocator.DestroyBuffer(resources.IndirectBuffer, resources.IndirectAllocation);
        _allocator.DestroyBuffer(resources.BoundsBuffer, resources.BoundsAllocation);
        _allocator.DestroyBuffer(resources.IndexBuffer, resources.IndexAllocation);
    }

    private void DispatchMeshletCulling(
        float yaw,
        float pitch,
        float cameraDistance,
        float aspectRatio,
        Vector3 cameraTarget)
    {
        if (_meshletCullSetLayout is null || _meshletCullDescriptorPool is null)
            return;

        MeshletCullPushConstants push = CreateMeshletCullPushConstants(
            yaw, pitch, cameraDistance, aspectRatio, cameraTarget);
        Span<VkDescriptorSet> sets = stackalloc VkDescriptorSet[1];
        Span<ByteSize32> dynamicOffsets = Span<ByteSize32>.Empty;
        int dispatches = 0;
        int candidates = 0;

        _commandBuffer.BindPipeline(VkPipelineBindPoint.Compute, _meshletCullPipeline);
        foreach (KeyValuePair<TerrainChunkCoord, GpuChunk> pair in _terrainChunks)
        {
            if (pair.Key.X < 0 || pair.Key.Y < 0 || pair.Key.Z < 0 ||
                pair.Value.MeshletResources is not GpuMeshletResources resources)
                continue;

            candidates += resources.MeshletCount;
            push.MeshletCount = checked((uint)resources.MeshletCount);
            _commandBuffer.PushConstants(
                _meshletCullPipelineLayout,
                VkShaderStageFlags.ComputeBit,
                0,
                MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref push, 1)));

            sets[0] = resources.DescriptorSet;
            _commandBuffer.BindDescriptorSets(
                VkPipelineBindPoint.Compute,
                _meshletCullPipelineLayout,
                0,
                sets,
                dynamicOffsets);
            _commandBuffer.Dispatch(
                (resources.MeshletCount + MeshletCullWorkgroupSize - 1) /
                    MeshletCullWorkgroupSize,
                1,
                1);
            dispatches++;
        }

        if (dispatches == 0)
            return;

        VkMemoryBarrier barrier = new VkMemoryBarrier
        {
            SrcAccessMask = VkAccessFlags.ShaderWriteBit,
            DstAccessMask = VkAccessFlags.IndirectCommandReadBit
        };
        _commandBuffer.PInvoke.vkCmdPipelineBarrier.Invoke(
            _commandBuffer.Handle,
            VkPipelineStageFlags.ComputeShaderBit,
            VkPipelineStageFlags.DrawIndirectBit,
            VkDependencyFlags.None,
            1,
            &barrier,
            0,
            null,
            0,
            null);

        if (++_meshletCullDiagnosticFrames >= 120)
        {
            TerrainDiagnostics.Gpu(
                $"MESHLET_CULL dispatches={dispatches} candidates={candidates}");
            _meshletCullDiagnosticFrames = 0;
        }
    }

    private static MeshletCullPushConstants CreateMeshletCullPushConstants(
        float yaw,
        float pitch,
        float cameraDistance,
        float aspectRatio,
        Vector3 cameraTarget)
    {
        var push = new MeshletCullPushConstants
        {
            CameraTargetExpansion = new Vector4(
                cameraTarget.X, cameraTarget.Y, cameraTarget.Z, 0f)
        };

        if (!float.IsFinite(yaw) ||
            !float.IsFinite(pitch) ||
            !float.IsFinite(cameraDistance) ||
            cameraDistance <= 0f ||
            !float.IsFinite(aspectRatio) ||
            aspectRatio <= 0f)
            return push;

        float sinYaw = MathF.Sin(yaw);
        float cosYaw = MathF.Cos(yaw);
        float sinPitch = MathF.Sin(pitch);
        float cosPitch = MathF.Cos(pitch);

        Vector3 forward = new(
            sinYaw * cosPitch,
            -sinPitch,
            -cosYaw * cosPitch);
        Vector3 right = new(cosYaw, 0f, sinYaw);
        Vector3 up = new(
            sinYaw * sinPitch,
            cosPitch,
            -cosYaw * sinPitch);

        float horizontalSlope = aspectRatio / 2.25f + 0.06f;
        float verticalSlope = 1f / 2.25f + 0.06f;
        float farDistance = 12_000f - cameraDistance;

        push.NearPlane = new Vector4(forward, cameraDistance - 0.1f);
        push.FarPlane = new Vector4(-forward, farDistance);
        push.LeftPlane = new Vector4(
            right + forward * horizontalSlope,
            horizontalSlope * cameraDistance);
        push.RightPlane = new Vector4(
            -right + forward * horizontalSlope,
            horizontalSlope * cameraDistance);
        push.BottomPlane = new Vector4(
            up + forward * verticalSlope,
            verticalSlope * cameraDistance);
        push.TopPlane = new Vector4(
            -up + forward * verticalSlope,
            verticalSlope * cameraDistance);
        return push;
    }

    private void DisposeMeshletGpuCulling()
    {
        if (!_meshletCullPipeline.IsNull())
            _device.DestroyPipeline(_meshletCullPipeline, null);
        if (!_meshletCullPipelineLayout.IsNull())
            _device.DestroyPipelineLayout(_meshletCullPipelineLayout, null);
        _meshletCullDescriptorPool?.Dispose();
        _meshletCullSetLayout?.Dispose();
        _meshletCullPipeline = default;
        _meshletCullPipelineLayout = default;
        _meshletCullDescriptorPool = null;
        _meshletCullSetLayout = null;
    }
}
