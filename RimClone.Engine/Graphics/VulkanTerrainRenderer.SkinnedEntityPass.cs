using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Brutal;
using Brutal.Memory;
using Brutal.ShaderCApi;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;
using RimClone.Engine.Characters;
using RimClone.Engine.Diagnostics;

namespace RimClone.Engine.Graphics;

internal sealed unsafe partial class VulkanTerrainRenderer
{
    private const int SkinnedInstanceCapacity = HumanoidUnitSystem.MaximumRenderInstances;
    private const int SkinnedBoneCapacity = HumanoidUnitSystem.MaximumUnits;
    private const int SkinnedVertexStride = 112;
    private const int SkinnedInstanceStride = 112;

    // std430 SkinnedVertex:
    // vec4 Position, vec4 Normal, vec4 UV, vec4 BaseColor,
    // uvec4 JointIndices, vec4 JointWeights, vec4 Material.
    [StructLayout(LayoutKind.Explicit, Size = SkinnedVertexStride)]
    private struct SkinnedGpuVertex
    {
        [FieldOffset(0)] public Vector4 Position;
        [FieldOffset(16)] public Vector4 Normal;
        [FieldOffset(32)] public Vector4 TexCoord;
        [FieldOffset(48)] public Vector4 BaseColor;
        [FieldOffset(64)] public uint JointX;
        [FieldOffset(68)] public uint JointY;
        [FieldOffset(72)] public uint JointZ;
        [FieldOffset(76)] public uint JointW;
        [FieldOffset(80)] public Vector4 JointWeights;
        [FieldOffset(96)] public Vector4 Material;
    }

    // std430 SkinnedInstance: mat4 model, vec4 tint, uvec4 metadata, uvec4 bodyMasks.
    // bodyMasks contain visible parts, clothing coverage and active cloth layers.
    [StructLayout(LayoutKind.Explicit, Size = SkinnedInstanceStride)]
    private struct SkinnedGpuInstance
    {
        [FieldOffset(0)] public Matrix4x4 Model;
        [FieldOffset(64)] public Vector4 Tint;
        [FieldOffset(80)] public uint BoneOffset;
        [FieldOffset(84)] public uint OwnerId;
        [FieldOffset(88)] public uint Flags;
        [FieldOffset(92)] public uint MetadataPadding;
        [FieldOffset(96)] public uint VisibleBodyPartsMask;
        [FieldOffset(100)] public uint CoveredBodyPartsMask;
        [FieldOffset(104)] public uint ClothLayersMask;
        [FieldOffset(108)] public uint Padding;
    }

    private HumanoidRigAsset? _humanoidRig;
    private VkBuffer _skinnedGeometryBuffer;
    private VmaAllocation _skinnedGeometryAllocation;
    private bool _skinnedGeometryCreated;
    private int _skinnedVertexBytes;
    private int _skinnedIndexOffset;
    private int _skinnedBufferBytes;
    private EntityFrameBuffer[] _skinnedInstanceBuffers = [];
    private EntityFrameBuffer[] _skinnedBoneBuffers = [];
    private VkDescriptorSetLayout _skinnedDescriptorSetLayout;
    private VkDescriptorPool _skinnedDescriptorPool;
    private VkDescriptorSet[] _skinnedDescriptorSets = [];
    private VkPipelineLayout _skinnedPipelineLayout;
    private VkPipeline _skinnedPipeline;
    private bool _skinnedDescriptorLayoutCreated;
    private bool _skinnedDescriptorPoolCreated;
    private bool _skinnedPipelineLayoutCreated;
    private bool _skinnedPipelineCreated;
    private bool _skinnedResourcesReady;
    private bool _skinnedInitAttempted;
    private int _skinnedPipelineWidth;
    private int _skinnedPipelineHeight;
    private int _skinnedWindowFrames;
    private long _skinnedWindowInstances;
    private int _skinnedWindowDrawCalls;
    private long _skinnedWindowStartTimestamp;

    public bool SkinnedEntityPassReady => _skinnedResourcesReady;

    public bool SetHumanoidRig(HumanoidRigAsset? rig)
    {
        if (rig is null)
            return false;
        if (_skinnedInitAttempted || _skinnedResourcesReady)
        {
            if (ReferenceEquals(_humanoidRig, rig))
                return _skinnedResourcesReady;
            throw new InvalidOperationException(
                "Humanoid rig must be assigned once before SkinnedEntityPass initialization.");
        }

        _humanoidRig = rig;
        return EnsureSkinnedEntityResources();
    }

    private static void ValidateSkinnedGpuLayouts()
    {
        static int Offset<T>(string field) where T : struct =>
            Marshal.OffsetOf<T>(field).ToInt32();

        bool valid =
            sizeof(HumanoidSkinVertex) == SkinnedVertexStride &&
            Offset<HumanoidSkinVertex>(nameof(HumanoidSkinVertex.Position)) == 0 &&
            Offset<HumanoidSkinVertex>(nameof(HumanoidSkinVertex.Normal)) == 16 &&
            Offset<HumanoidSkinVertex>(nameof(HumanoidSkinVertex.TexCoord)) == 32 &&
            Offset<HumanoidSkinVertex>(nameof(HumanoidSkinVertex.BodyPartId)) == 40 &&
            Offset<HumanoidSkinVertex>(nameof(HumanoidSkinVertex.GeometryLayer)) == 44 &&
            Offset<HumanoidSkinVertex>(nameof(HumanoidSkinVertex.BaseColor)) == 48 &&
            Offset<HumanoidSkinVertex>(nameof(HumanoidSkinVertex.JointIndices)) == 64 &&
            Offset<HumanoidSkinVertex>(nameof(HumanoidSkinVertex.JointWeights)) == 80 &&
            Offset<HumanoidSkinVertex>(nameof(HumanoidSkinVertex.Material)) == 96 &&
            sizeof(SkinnedGpuVertex) == SkinnedVertexStride &&
            Offset<SkinnedGpuVertex>(nameof(SkinnedGpuVertex.Position)) == 0 &&
            Offset<SkinnedGpuVertex>(nameof(SkinnedGpuVertex.Normal)) == 16 &&
            Offset<SkinnedGpuVertex>(nameof(SkinnedGpuVertex.TexCoord)) == 32 &&
            Offset<SkinnedGpuVertex>(nameof(SkinnedGpuVertex.BaseColor)) == 48 &&
            Offset<SkinnedGpuVertex>(nameof(SkinnedGpuVertex.JointX)) == 64 &&
            Offset<SkinnedGpuVertex>(nameof(SkinnedGpuVertex.JointY)) == 68 &&
            Offset<SkinnedGpuVertex>(nameof(SkinnedGpuVertex.JointZ)) == 72 &&
            Offset<SkinnedGpuVertex>(nameof(SkinnedGpuVertex.JointW)) == 76 &&
            Offset<SkinnedGpuVertex>(nameof(SkinnedGpuVertex.JointWeights)) == 80 &&
            Offset<SkinnedGpuVertex>(nameof(SkinnedGpuVertex.Material)) == 96 &&
            sizeof(SkinnedGpuInstance) == SkinnedInstanceStride &&
            Offset<SkinnedGpuInstance>(nameof(SkinnedGpuInstance.Model)) == 0 &&
            Offset<SkinnedGpuInstance>(nameof(SkinnedGpuInstance.Tint)) == 64 &&
            Offset<SkinnedGpuInstance>(nameof(SkinnedGpuInstance.BoneOffset)) == 80 &&
            Offset<SkinnedGpuInstance>(nameof(SkinnedGpuInstance.OwnerId)) == 84 &&
            Offset<SkinnedGpuInstance>(nameof(SkinnedGpuInstance.Flags)) == 88 &&
            Offset<SkinnedGpuInstance>(nameof(SkinnedGpuInstance.MetadataPadding)) == 92 &&
            Offset<SkinnedGpuInstance>(nameof(SkinnedGpuInstance.VisibleBodyPartsMask)) == 96 &&
            Offset<SkinnedGpuInstance>(nameof(SkinnedGpuInstance.CoveredBodyPartsMask)) == 100 &&
            Offset<SkinnedGpuInstance>(nameof(SkinnedGpuInstance.ClothLayersMask)) == 104 &&
            Offset<SkinnedGpuInstance>(nameof(SkinnedGpuInstance.Padding)) == 108 &&
            sizeof(Matrix4x4) == 64;

        if (!valid)
            throw new InvalidOperationException(
                $"Skinned std430 ABI mismatch: vertex={sizeof(SkinnedGpuVertex)}/{SkinnedVertexStride}, " +
                $"instance={sizeof(SkinnedGpuInstance)}/{SkinnedInstanceStride}.");
    }

    private bool EnsureSkinnedEntityResources()
    {
        if (_humanoidRig is null || !_entityMeshCatalogAssigned)
            return false;

        if (_skinnedResourcesReady)
            return true;
        if (_skinnedInitAttempted)
            return false;

        _skinnedInitAttempted = true;
        long started = Stopwatch.GetTimestamp();
        try
        {
            // This initializes the existing PBR arrays and render resources.
            // Skinned and static entities then share the same render pass,
            // descriptor-backed material arrays and terrain depth attachment.
            if (!EnsureEntityInstancedResources())
                throw new InvalidOperationException("Shared EntityInstancedPass/PBR resources are not ready.");

            ValidateSkinnedGpuLayouts();
            CreateSkinnedGeometryBuffer();
            CreateSkinnedFrameBuffers();
            CreateSkinnedDescriptorResources();
            CreateSkinnedPipeline();

            _skinnedResourcesReady = true;
            TerrainDiagnostics.Gpu(
                $"SKINNED_PASS_READY vertices={_humanoidRig.VertexCount} " +
                $"triangles={_humanoidRig.TriangleCount} joints={_humanoidRig.JointCount} " +
                $"vertexStride={SkinnedVertexStride} instanceStride={SkinnedInstanceStride} " +
                $"framesInFlight={FramesInFlight} depth=shared-terrain pbr=shared-entity");
            return true;
        }
        catch (Exception exception)
        {
            TerrainDiagnostics.Gpu(
                $"SKINNED_PASS_INIT_FAILED elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###} " +
                $"error={exception.GetBaseException().Message}");
            DestroySkinnedEntityPass();
            return false;
        }
    }

    private void CreateSkinnedGeometryBuffer()
    {
        HumanoidRigAsset rig = _humanoidRig
            ?? throw new InvalidOperationException("SkinnedEntityPass has no rig.");
        if (rig.JointCount is < 1 or > HumanoidRigAsset.MaximumJointCount ||
            rig.Vertices.Length == 0 ||
            rig.Indices.Length == 0 ||
            rig.Indices.Length % 3 != 0)
            throw new InvalidOperationException(
                $"Invalid humanoid geometry: vertices={rig.Vertices.Length}, indices={rig.Indices.Length}, joints={rig.JointCount}.");

        var vertices = new SkinnedGpuVertex[rig.Vertices.Length];
        for (int i = 0; i < vertices.Length; i++)
        {
            HumanoidSkinVertex source = rig.Vertices[i];
            vertices[i] = new SkinnedGpuVertex
            {
                Position = new Vector4(source.Position, 1f),
                Normal = new Vector4(source.Normal, 0f),
                TexCoord = new Vector4(
                    source.TexCoord, source.BodyPartId, source.GeometryLayer),
                BaseColor = source.BaseColor,
                JointX = checked((uint)source.JointIndices.X),
                JointY = checked((uint)source.JointIndices.Y),
                JointZ = checked((uint)source.JointIndices.Z),
                JointW = checked((uint)source.JointIndices.W),
                JointWeights = source.JointWeights,
                Material = source.Material
            };
        }

        int vertexBytes = MemoryMarshal.AsBytes(vertices.AsSpan()).Length;
        int indexBytes = MemoryMarshal.AsBytes(rig.Indices.AsSpan()).Length;
        _skinnedVertexBytes = vertexBytes;
        _skinnedIndexOffset = vertexBytes;
        _skinnedBufferBytes = checked(vertexBytes + indexBytes);
        int totalBytes = Math.Max(256, _skinnedBufferBytes);

        VkResult result = _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = ByteSize.Of(totalBytes),
                Usage = VkBufferUsageFlags.StorageBufferBit | VkBufferUsageFlags.IndexBufferBit,
                SharingMode = VkSharingMode.Exclusive
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit |
                        VmaAllocationCreateFlags.MappedBit
            },
            out _skinnedGeometryBuffer,
            out _skinnedGeometryAllocation,
            out VmaAllocationInfo info);
        if (result != VkResult.Success)
            throw new InvalidOperationException($"Skinned geometry VMA allocation failed: {result}.");
        _skinnedGeometryCreated = true;
        if (info.PMappedData == null)
            throw new InvalidOperationException("Skinned geometry allocation was not mapped.");

        Span<byte> mapped = new(info.PMappedData, totalBytes);
        MemoryMarshal.AsBytes(vertices.AsSpan()).CopyTo(mapped);
        MemoryMarshal.AsBytes(rig.Indices.AsSpan()).CopyTo(mapped[_skinnedIndexOffset..]);
        _allocator.FlushAllocation(
            _skinnedGeometryAllocation,
            ByteSize.Zero,
            ByteSize.Of(_skinnedBufferBytes));
    }

    private void CreateSkinnedFrameBuffers()
    {
        _skinnedInstanceBuffers = new EntityFrameBuffer[FramesInFlight];
        _skinnedBoneBuffers = new EntityFrameBuffer[FramesInFlight];

        int instanceBytes = checked(SkinnedInstanceCapacity * SkinnedInstanceStride);
        int boneBytes = checked(
            SkinnedBoneCapacity * HumanoidRigAsset.MaximumJointCount * sizeof(Matrix4x4));

        for (int frame = 0; frame < FramesInFlight; frame++)
        {
            _skinnedInstanceBuffers[frame] = CreateSkinnedHostBuffer(instanceBytes, $"instances-{frame}");
            _skinnedBoneBuffers[frame] = CreateSkinnedHostBuffer(boneBytes, $"bones-{frame}");
        }
    }

    private EntityFrameBuffer CreateSkinnedHostBuffer(int byteCount, string name)
    {
        VkResult result = _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = ByteSize.Of(byteCount),
                Usage = VkBufferUsageFlags.StorageBufferBit,
                SharingMode = VkSharingMode.Exclusive
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit |
                        VmaAllocationCreateFlags.MappedBit
            },
            out VkBuffer buffer,
            out VmaAllocation allocation,
            out VmaAllocationInfo info);
        if (result != VkResult.Success)
            throw new InvalidOperationException($"Skinned {name} allocation failed: {result}.");
        if (info.PMappedData == null)
        {
            _allocator.DestroyBuffer(buffer, allocation);
            throw new InvalidOperationException($"Skinned {name} allocation is not mapped.");
        }

        return new EntityFrameBuffer
        {
            Buffer = buffer,
            Allocation = allocation,
            Mapped = info.PMappedData
        };
    }

    private void CreateSkinnedDescriptorResources()
    {
        if (!_skinnedGeometryCreated ||
            _skinnedInstanceBuffers.Length != FramesInFlight ||
            _skinnedBoneBuffers.Length != FramesInFlight)
            throw new InvalidOperationException("Skinned buffers must exist before descriptor allocation.");

        VkImageView[] textureViews = EntityPbrTextureViews;
        if (_entityPbrSampler.IsNull() || textureViews.Length != 4 ||
            textureViews.Any(view => view.IsNull()))
            throw new InvalidOperationException("Shared entity PBR texture arrays are not ready.");

        const int storageBindings = 3;
        const int textureBindings = 4;
        const int bindingCount = storageBindings + textureBindings;
        VkDescriptorSetLayoutBinding* bindings =
            stackalloc VkDescriptorSetLayoutBinding[bindingCount];
        for (int binding = 0; binding < storageBindings; binding++)
        {
            bindings[binding] = new VkDescriptorSetLayoutBinding
            {
                Binding = binding,
                DescriptorType = VkDescriptorType.StorageBuffer,
                DescriptorCount = 1,
                StageFlags = VkShaderStageFlags.VertexBit
            };
        }
        for (int texture = 0; texture < textureBindings; texture++)
        {
            bindings[storageBindings + texture] = new VkDescriptorSetLayoutBinding
            {
                Binding = storageBindings + texture,
                DescriptorType = VkDescriptorType.CombinedImageSampler,
                DescriptorCount = 1,
                StageFlags = VkShaderStageFlags.FragmentBit
            };
        }

        _skinnedDescriptorSetLayout = _device.CreateDescriptorSetLayout(
            new VkDescriptorSetLayoutCreateInfo
            {
                BindingCount = bindingCount,
                Bindings = bindings
            }, null);
        _skinnedDescriptorLayoutCreated = true;

        VkDescriptorPoolSize* sizes = stackalloc VkDescriptorPoolSize[2];
        sizes[0] = new VkDescriptorPoolSize
        {
            Type = VkDescriptorType.StorageBuffer,
            DescriptorCount = FramesInFlight * storageBindings
        };
        sizes[1] = new VkDescriptorPoolSize
        {
            Type = VkDescriptorType.CombinedImageSampler,
            DescriptorCount = FramesInFlight * textureBindings
        };
        _skinnedDescriptorPool = _device.CreateDescriptorPool(
            new VkDescriptorPoolCreateInfo
            {
                MaxSets = FramesInFlight,
                PoolSizeCount = 2,
                PoolSizes = sizes
            }, null);
        _skinnedDescriptorPoolCreated = true;

        VkDescriptorSetLayout* layouts = stackalloc VkDescriptorSetLayout[FramesInFlight];
        for (int i = 0; i < FramesInFlight; i++)
            layouts[i] = _skinnedDescriptorSetLayout;
        _skinnedDescriptorSets = new VkDescriptorSet[FramesInFlight];
        _device.AllocateDescriptorSets(
            new VkDescriptorSetAllocateInfo
            {
                DescriptorPool = _skinnedDescriptorPool,
                DescriptorSetCount = FramesInFlight,
                SetLayouts = layouts
            },
            _skinnedDescriptorSets);

        VkDescriptorBufferInfo* buffers =
            stackalloc VkDescriptorBufferInfo[FramesInFlight * storageBindings];
        VkDescriptorImageInfo* images =
            stackalloc VkDescriptorImageInfo[FramesInFlight * textureBindings];
        VkWriteDescriptorSet* writes =
            stackalloc VkWriteDescriptorSet[FramesInFlight * bindingCount];

        int instanceRange = checked(SkinnedInstanceCapacity * SkinnedInstanceStride);
        int boneRange = checked(
            SkinnedBoneCapacity * HumanoidRigAsset.MaximumJointCount * sizeof(Matrix4x4));

        for (int frame = 0; frame < FramesInFlight; frame++)
        {
            int bufferBase = frame * storageBindings;
            buffers[bufferBase] = new VkDescriptorBufferInfo
            {
                Buffer = _skinnedGeometryBuffer,
                Offset = ByteSize.Zero,
                Range = ByteSize.Of(_skinnedVertexBytes)
            };
            buffers[bufferBase + 1] = new VkDescriptorBufferInfo
            {
                Buffer = _skinnedInstanceBuffers[frame].Buffer,
                Offset = ByteSize.Zero,
                Range = ByteSize.Of(instanceRange)
            };
            buffers[bufferBase + 2] = new VkDescriptorBufferInfo
            {
                Buffer = _skinnedBoneBuffers[frame].Buffer,
                Offset = ByteSize.Zero,
                Range = ByteSize.Of(boneRange)
            };

            for (int binding = 0; binding < storageBindings; binding++)
            {
                writes[frame * bindingCount + binding] = new VkWriteDescriptorSet
                {
                    DstSet = _skinnedDescriptorSets[frame],
                    DstBinding = binding,
                    DescriptorCount = 1,
                    DescriptorType = VkDescriptorType.StorageBuffer,
                    BufferInfo = &buffers[bufferBase + binding]
                };
            }

            for (int texture = 0; texture < textureBindings; texture++)
            {
                int imageIndex = frame * textureBindings + texture;
                images[imageIndex] = new VkDescriptorImageInfo
                {
                    Sampler = _entityPbrSampler,
                    ImageView = textureViews[texture],
                    ImageLayout = VkImageLayout.ShaderReadOnlyOptimal
                };
                writes[frame * bindingCount + storageBindings + texture] = new VkWriteDescriptorSet
                {
                    DstSet = _skinnedDescriptorSets[frame],
                    DstBinding = storageBindings + texture,
                    DescriptorCount = 1,
                    DescriptorType = VkDescriptorType.CombinedImageSampler,
                    ImageInfo = &images[imageIndex]
                };
            }
        }

        _device.UpdateDescriptorSets(
            new ReadOnlySpan<VkWriteDescriptorSet>(writes, FramesInFlight * bindingCount), []);
    }

    private void CreateSkinnedPipeline()
    {
        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();
        byte[] vertexSource = ReadEmbeddedResource(
            "RimClone.Engine.Graphics.Shaders.SkinnedEntity.vert");
        byte[] fragmentSource = ReadEmbeddedResource(
            "RimClone.Engine.Graphics.Shaders.SkinnedEntity.frag");

        using var vertexSpirv = compiler.Compile(
            vertexSource, ShaderKind.VertexShader,
            "skinned-entity-vertex"u8, "main"u8, options);
        using var fragmentSpirv = compiler.Compile(
            fragmentSource, ShaderKind.FragmentShader,
            "skinned-entity-fragment"u8, "main"u8, options);

        VkShaderModule vertexModule = ShaderModuleExtensions.FromSpirv(
            _device,
            new ReadOnlySpan<byte>(vertexSpirv.GetBytes(), checked((int)vertexSpirv.GetLength())),
            null);
        VkShaderModule fragmentModule = ShaderModuleExtensions.FromSpirv(
            _device,
            new ReadOnlySpan<byte>(fragmentSpirv.GetBytes(), checked((int)fragmentSpirv.GetLength())),
            null);
        bool stagesOwnModules = false;

        try
        {
            using var stages = new ShaderStages(
                _device,
                [
                    Presets.ShaderStage.Vertex(vertexModule),
                    Presets.ShaderStage.Fragment(fragmentModule)
                ], null);
            stagesOwnModules = true;
            vertexModule = default;
            fragmentModule = default;

            VkPushConstantRange pushRange = new()
            {
                StageFlags = VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                Offset = (ByteSize32)0,
                Size = (ByteSize32)EntityPushConstantSize
            };
            VkDescriptorSetLayout setLayout = _skinnedDescriptorSetLayout;
            _skinnedPipelineLayout = _device.CreatePipelineLayout(
                new VkPipelineLayoutCreateInfo
                {
                    SetLayoutCount = 1,
                    SetLayouts = &setLayout,
                    PushConstantRangeCount = 1,
                    PushConstantRanges = &pushRange
                }, null);
            _skinnedPipelineLayoutCreated = true;

            // Vertex data is read from std430 SSBO set=0,binding=0, not a Vulkan vertex buffer.
            // Binding/attribute counts intentionally remain zero; C# validates the seven lanes.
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
                DepthTestEnable = true,
                DepthWriteEnable = true,
                DepthCompareOp = VkCompareOp.LessOrEqual,
                DepthBoundsTestEnable = false,
                StencilTestEnable = false
            };
            VkPipelineColorBlendAttachmentState blendAttachment = new()
            {
                BlendEnable = true,
                SrcColorBlendFactor = VkBlendFactor.SrcAlpha,
                DstColorBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
                ColorBlendOp = VkBlendOp.Add,
                SrcAlphaBlendFactor = VkBlendFactor.One,
                DstAlphaBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
                AlphaBlendOp = VkBlendOp.Add,
                ColorWriteMask = VkColorComponentFlags.RBit |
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

            _skinnedPipeline = _device.CreateGraphicsPipeline(
                VkPipelineCache.NullHandle,
                new VkGraphicsPipelineCreateInfo
                {
                    StageCount = stages.Count,
                    Stages = stages,
                    VertexInputState = &vertexInput,
                    InputAssemblyState = Presets.InputAssembly.TriangleList,
                    ViewportState = &viewportState,
                    RasterizationState = rasterization,
                    MultisampleState = Presets.Multisample.None,
                    DepthStencilState = &depthState,
                    ColorBlendState = &blendState,
                    Layout = _skinnedPipelineLayout,
                    RenderPass = _renderPass,
                    Subpass = 0
                }, null);
            _skinnedPipelineCreated = true;
            _skinnedPipelineWidth = _extent.Width;
            _skinnedPipelineHeight = _extent.Height;
        }
        finally
        {
            if (!vertexModule.IsNull())
                _device.DestroyShaderModule(vertexModule, null);
            if (!fragmentModule.IsNull())
                _device.DestroyShaderModule(fragmentModule, null);
            _ = stagesOwnModules;
        }
    }

    private int PrepareSkinnedEntityPass(
        CommandBuffer commandBuffer,
        int frameIndex,
        ReadOnlySpan<HumanoidRenderInstance> instances,
        ReadOnlySpan<Matrix4x4> boneMatrices)
    {
        if (instances.IsEmpty || boneMatrices.IsEmpty ||
            !_skinnedResourcesReady || _humanoidRig is null)
            return 0;

        if (instances.Length > SkinnedInstanceCapacity ||
            boneMatrices.Length > SkinnedBoneCapacity * HumanoidRigAsset.MaximumJointCount)
            throw new ArgumentOutOfRangeException(
                nameof(instances),
                $"Skinned upload exceeds capacity: instances={instances.Length}, bones={boneMatrices.Length}.");

        EntityFrameBuffer instanceFrame = _skinnedInstanceBuffers[frameIndex];
        Span<SkinnedGpuInstance> gpuInstances =
            new((SkinnedGpuInstance*)instanceFrame.Mapped, instances.Length);
        for (int i = 0; i < instances.Length; i++)
        {
            HumanoidRenderInstance source = instances[i];
            if (source.BoneOffset < 0 ||
                source.BoneOffset + _humanoidRig.JointCount > boneMatrices.Length)
                throw new InvalidOperationException(
                    $"Humanoid {source.OwnerId} references an invalid boneOffset={source.BoneOffset}.");

            Matrix4x4 model =
                Matrix4x4.CreateScale(source.Scale) *
                Matrix4x4.CreateFromQuaternion(source.Rotation) *
                Matrix4x4.CreateTranslation(source.Position);
            gpuInstances[i] = new SkinnedGpuInstance
            {
                // System.Numerics row-major bytes are read by std430 mat4 as
                // the transposed column-vector transform expected by GLSL.
                Model = model,
                Tint = source.Tint,
                BoneOffset = checked((uint)source.BoneOffset),
                OwnerId = source.OwnerId,
                Flags = source.WardrobeEnabled ? 1u : 0u,
                MetadataPadding = 0u,
                VisibleBodyPartsMask = source.VisibleBodyPartsMask,
                CoveredBodyPartsMask = source.CoveredBodyPartsMask,
                ClothLayersMask = source.ClothLayersMask,
                Padding = 0u
            };
        }

        EntityFrameBuffer boneFrame = _skinnedBoneBuffers[frameIndex];
        Span<Matrix4x4> gpuBones = new((Matrix4x4*)boneFrame.Mapped, boneMatrices.Length);
        boneMatrices.CopyTo(gpuBones);

        int instanceBytes = checked(instances.Length * SkinnedInstanceStride);
        int boneBytes = checked(boneMatrices.Length * sizeof(Matrix4x4));
        _allocator.FlushAllocation(
            instanceFrame.Allocation, ByteSize.Zero, ByteSize.Of(instanceBytes));
        _allocator.FlushAllocation(
            boneFrame.Allocation, ByteSize.Zero, ByteSize.Of(boneBytes));

        // Host-to-vertex-shader/index-input dependency is recorded before the
        // render pass, as in EntityInstancedPass (no subpass self-dependency).
        VkBufferMemoryBarrier* barriers = stackalloc VkBufferMemoryBarrier[3];
        barriers[0] = new VkBufferMemoryBarrier
        {
            SrcAccessMask = VkAccessFlags.HostWriteBit,
            DstAccessMask = VkAccessFlags.ShaderReadBit,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Buffer = instanceFrame.Buffer,
            Offset = ByteSize.Zero,
            Size = ByteSize.Of(instanceBytes)
        };
        barriers[1] = new VkBufferMemoryBarrier
        {
            SrcAccessMask = VkAccessFlags.HostWriteBit,
            DstAccessMask = VkAccessFlags.ShaderReadBit,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Buffer = boneFrame.Buffer,
            Offset = ByteSize.Zero,
            Size = ByteSize.Of(boneBytes)
        };
        barriers[2] = new VkBufferMemoryBarrier
        {
            SrcAccessMask = VkAccessFlags.HostWriteBit,
            DstAccessMask = VkAccessFlags.ShaderReadBit | VkAccessFlags.IndexReadBit,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Buffer = _skinnedGeometryBuffer,
            Offset = ByteSize.Zero,
            Size = ByteSize.Of(_skinnedBufferBytes)
        };
        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.HostBit,
            VkPipelineStageFlags.VertexShaderBit | VkPipelineStageFlags.VertexInputBit,
            VkDependencyFlags.None, [],
            new ReadOnlySpan<VkBufferMemoryBarrier>(barriers, 3), []);

        return instances.Length;
    }

    private void DrawSkinnedEntityPass(
        CommandBuffer commandBuffer,
        int frameIndex,
        int instanceCount,
        float yaw,
        float pitch,
        float cameraDistance,
        float cameraFovDegrees,
        Vector3 cameraTarget,
        bool aiVision,
        Vector3 sunDirection,
        float directIntensity)
    {
        int drawCalls = 0;
        if (instanceCount > 0 && _skinnedResourcesReady)
        {
            TerrainCameraBasis basis = TerrainCameraBasis.Create(
                yaw, pitch, cameraDistance, cameraTarget, cameraFovDegrees,
                _extent.Width, _extent.Height);
            EntityPushConstants push = new()
            {
                CameraPosition = new Vector4(basis.Position, 0f),
                Forward = new Vector4(basis.Forward, 0f),
                Right = new Vector4(basis.Right, 0f),
                Up = new Vector4(basis.Up, 0f),
                Projection = new Vector4(
                    basis.FocalLength, basis.Aspect, EntityNearPlane, EntityFarPlane),
                Effects = new Vector4(aiVision ? 1f : 0f, 0f, 0f, 0f),
                Sun = new Vector4(
                    sunDirection.LengthSquared() > 1e-6f
                        ? Vector3.Normalize(sunDirection)
                        : Vector3.Normalize(new Vector3(-0.35f, 0.82f, -0.44f)),
                    Math.Clamp(directIntensity, 0f, 1f))
            };

            commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _skinnedPipeline);
            commandBuffer.BindDescriptorSets(
                VkPipelineBindPoint.Graphics,
                _skinnedPipelineLayout,
                0,
                [_skinnedDescriptorSets[frameIndex]],
                []);
            commandBuffer.PushConstants(
                _skinnedPipelineLayout,
                VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                ByteSize.Zero,
                push);
            commandBuffer.PInvoke.vkCmdBindIndexBuffer.Invoke(
                commandBuffer.Handle,
                _skinnedGeometryBuffer,
                ByteSize.Of(_skinnedIndexOffset),
                VkIndexType.UInt32);
            // Draw both immutable index ranges once. The vertex shader tags
            // each triangle with its source layer and body-part id; each
            // instance discards the wrong range and hidden/severed parts.
            commandBuffer.PInvoke.vkCmdDrawIndexed.Invoke(
                commandBuffer.Handle,
                _humanoidRig!.BodyIndexCount,
                instanceCount,
                0,
                0,
                0);
            if (_humanoidRig.WardrobeIndexCount > 0)
            {
                commandBuffer.PInvoke.vkCmdDrawIndexed.Invoke(
                    commandBuffer.Handle,
                    _humanoidRig.WardrobeIndexCount,
                    instanceCount,
                    _humanoidRig.WardrobeFirstIndex,
                    0,
                    0);
                drawCalls = 2;
            }
            else
            {
                drawCalls = 1;
            }
        }

        _skinnedWindowFrames++;
        _skinnedWindowInstances += instanceCount;
        _skinnedWindowDrawCalls += drawCalls;
        if (_skinnedWindowFrames >= 120)
        {
            double elapsedMs = _skinnedWindowStartTimestamp == 0
                ? 0d
                : Stopwatch.GetElapsedTime(_skinnedWindowStartTimestamp).TotalMilliseconds;
            TerrainDiagnostics.Gpu(
                $"SKINNED_PASS_WINDOW frames={_skinnedWindowFrames} " +
                $"instances={_skinnedWindowInstances} drawCalls={_skinnedWindowDrawCalls} " +
                $"joints={_humanoidRig?.JointCount ?? 0} depth=shared-terrain aiVision={aiVision} " +
                $"elapsedMs={elapsedMs:0.###}");
            _skinnedWindowFrames = 0;
            _skinnedWindowInstances = 0;
            _skinnedWindowDrawCalls = 0;
            _skinnedWindowStartTimestamp = Stopwatch.GetTimestamp();
        }
    }

    private void DestroySkinnedEntityPass()
    {
        if (_skinnedPipelineCreated)
            _device.DestroyPipeline(_skinnedPipeline, null);
        _skinnedPipelineCreated = false;

        if (_skinnedPipelineLayoutCreated)
            _device.DestroyPipelineLayout(_skinnedPipelineLayout, null);
        _skinnedPipelineLayoutCreated = false;

        if (_skinnedDescriptorPoolCreated)
            _device.DestroyDescriptorPool(_skinnedDescriptorPool, null);
        _skinnedDescriptorPoolCreated = false;
        _skinnedDescriptorSets = [];

        if (_skinnedDescriptorLayoutCreated)
            _device.DestroyDescriptorSetLayout(_skinnedDescriptorSetLayout, null);
        _skinnedDescriptorLayoutCreated = false;

        DestroySkinnedBuffers(_skinnedInstanceBuffers);
        DestroySkinnedBuffers(_skinnedBoneBuffers);
        _skinnedInstanceBuffers = [];
        _skinnedBoneBuffers = [];

        if (_skinnedGeometryCreated)
            _allocator.DestroyBuffer(_skinnedGeometryBuffer, _skinnedGeometryAllocation);
        _skinnedGeometryCreated = false;
        _skinnedVertexBytes = 0;
        _skinnedIndexOffset = 0;
        _skinnedBufferBytes = 0;
        _skinnedResourcesReady = false;
    }

    private void DestroySkinnedBuffers(EntityFrameBuffer[] buffers)
    {
        for (int i = 0; i < buffers.Length; i++)
            if (!buffers[i].Buffer.IsNull())
                _allocator.DestroyBuffer(buffers[i].Buffer, buffers[i].Allocation);
    }
}
