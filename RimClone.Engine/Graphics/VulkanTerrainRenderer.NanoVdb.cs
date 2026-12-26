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
    private VkBuffer _nanoVdbGridBuffer;
    private VmaAllocation _nanoVdbGridAllocation;
    private bool _nanoVdbGridCreated;

    private VkDescriptorSetLayout _nanoVdbDescriptorSetLayout;
    private bool _nanoVdbDescriptorSetLayoutCreated;
    private VkDescriptorPool _nanoVdbDescriptorPool;
    private bool _nanoVdbDescriptorPoolCreated;
    private VkDescriptorSet _nanoVdbDescriptorSet;

    private VkPipelineLayout _nanoVdbPipelineLayout;
    private bool _nanoVdbPipelineLayoutCreated;
    private VkPipeline _nanoVdbPipeline;
    private bool _nanoVdbPipelineCreated;
    private bool _nanoVdbReady;

    private float _nanoVdbVoxelSizeX;
    private float _nanoVdbVoxelSizeY;
    private float _nanoVdbVoxelSizeZ;

    public void LoadNanoVdbPreviewFromEnvironment()
    {
        string? path = Environment.GetEnvironmentVariable("RIMCLONE_NANOVDB_RAW_GRID");
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            NanoVdbGridInfo info = NanoVdbRawGrid.ValidateFloatLevelSet(bytes);

            int maxStorageBufferRange = _physicalDevice.GetProperties().Limits.MaxStorageBufferRange;
            if (maxStorageBufferRange <= 0 || bytes.Length > maxStorageBufferRange)
                throw new NotSupportedException(
                    $"NanoVDB grid is {bytes.Length} bytes; maxStorageBufferRange={maxStorageBufferRange}.");

            _nanoVdbVoxelSizeX = (float)info.VoxelSizeX;
            _nanoVdbVoxelSizeY = (float)info.VoxelSizeY;
            _nanoVdbVoxelSizeZ = (float)info.VoxelSizeZ;

            UploadNanoVdbGrid(bytes);
            CreateNanoVdbPipeline();
            _nanoVdbReady = true;

            TerrainDiagnostics.Gpu(
                $"NANOVDB_GPU_RENDER_READY bytes={info.GridBytes} versionMajor={info.MajorVersion} " +
                $"gridClass=LevelSet gridType=Float voxel=({_nanoVdbVoxelSizeX:0.###}," +
                $"{_nanoVdbVoxelSizeY:0.###},{_nanoVdbVoxelSizeZ:0.###}) pass=fragment-raymarch");
        }
        catch (Exception exception)
        {
            DestroyNanoVdbResources();
            TerrainDiagnostics.Gpu(
                $"NANOVDB_GPU_RENDER status=FAIL type={exception.GetType().Name} message={exception.Message}");
            Console.Error.WriteLine($"NanoVDB preview initialization failed: {exception}");
        }
    }

    public void DrawNanoVdbVolume(
        CommandBuffer commandBuffer,
        float yaw,
        float pitch,
        float cameraDistance,
        float aspectRatio)
    {
        if (!_nanoVdbReady)
            return;

        commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _nanoVdbPipeline);

        VkDescriptorSet* descriptorSets = stackalloc VkDescriptorSet[1];
        descriptorSets[0] = _nanoVdbDescriptorSet;
        commandBuffer.BindDescriptorSets(
            VkPipelineBindPoint.Graphics,
            _nanoVdbPipelineLayout,
            0,
            new ReadOnlySpan<VkDescriptorSet>(descriptorSets, 1),
            []);

        Span<float> pushConstants = stackalloc float[12]
        {
            yaw,
            pitch,
            cameraDistance,
            aspectRatio,
            _extent.Width,
            _extent.Height,
            _nanoVdbVoxelSizeX,
            _nanoVdbVoxelSizeY,
            _nanoVdbVoxelSizeZ,
            22f,
            0f,
            0f
        };
        commandBuffer.PushConstants(
            _nanoVdbPipelineLayout,
            VkShaderStageFlags.FragmentBit,
            0,
            MemoryMarshal.AsBytes(pushConstants));
        commandBuffer.Draw(3, 1, 0, 0);
    }

    private void UploadNanoVdbGrid(byte[] gridBytes)
    {
        ByteSize gridSize = ByteSize.Of(gridBytes.Length);
        VkBuffer stagingBuffer = default;
        VmaAllocation stagingAllocation = default;
        bool stagingCreated = false;
        VkFence fence = default;
        bool fenceCreated = false;

        try
        {
            VkResult stagingResult = _allocator.CreateBuffer(
                new VkBufferCreateInfo
                {
                    Size = gridSize,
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
                throw new InvalidOperationException($"NanoVDB staging buffer allocation failed: {stagingResult}.");

            gridBytes.AsSpan().CopyTo(
                new Span<byte>((void*)stagingInfo.PMappedData, gridBytes.Length));
            _allocator.FlushAllocation(stagingAllocation, ByteSize.Zero, gridSize);

            VkResult gridResult = _allocator.CreateBuffer(
                new VkBufferCreateInfo
                {
                    Size = gridSize,
                    Usage = VkBufferUsageFlags.TransferDstBit | VkBufferUsageFlags.StorageBufferBit,
                    SharingMode = VkSharingMode.Exclusive
                },
                new VmaAllocationCreateInfo { Usage = VmaMemoryUsage.Auto },
                out _nanoVdbGridBuffer,
                out _nanoVdbGridAllocation,
                out _);
            _nanoVdbGridCreated = gridResult == VkResult.Success;
            if (gridResult != VkResult.Success)
                throw new InvalidOperationException($"NanoVDB device buffer allocation failed: {gridResult}.");

            CommandBuffer[] commandBuffers = new CommandBuffer[1];
            _device.AllocateCommandBuffers(
                new VkCommandBufferAllocateInfo
                {
                    CommandPool = _commandPool,
                    Level = VkCommandBufferLevel.Primary
                },
                commandBuffers);

            CommandBuffer commandBuffer = commandBuffers[0];
            commandBuffer.Begin(new VkCommandBufferBeginInfo
            {
                Flags = VkCommandBufferUsageFlags.OneTimeSubmitBit
            });

            VkBufferMemoryBarrier stagingBarrier = new()
            {
                SrcAccessMask = VkAccessFlags.HostWriteBit,
                DstAccessMask = VkAccessFlags.TransferReadBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = stagingBuffer,
                Offset = ByteSize.Zero,
                Size = gridSize
            };
            commandBuffer.PipelineBarrier(
                VkPipelineStageFlags.HostBit,
                VkPipelineStageFlags.TransferBit,
                VkDependencyFlags.None,
                [],
                [stagingBarrier],
                []);

            VkBufferCopy copy = new()
            {
                SrcOffset = ByteSize.Zero,
                DstOffset = ByteSize.Zero,
                Size = gridSize
            };
            commandBuffer.CopyBuffer(stagingBuffer, _nanoVdbGridBuffer, [copy]);

            VkBufferMemoryBarrier shaderReadBarrier = new()
            {
                SrcAccessMask = VkAccessFlags.TransferWriteBit,
                DstAccessMask = VkAccessFlags.ShaderReadBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = _nanoVdbGridBuffer,
                Offset = ByteSize.Zero,
                Size = gridSize
            };
            commandBuffer.PipelineBarrier(
                VkPipelineStageFlags.TransferBit,
                VkPipelineStageFlags.FragmentShaderBit,
                VkDependencyFlags.None,
                [],
                [shaderReadBarrier],
                []);
            commandBuffer.End();

            fence = _device.CreateFence(VkFenceCreateFlags.None, null);
            fenceCreated = true;
            _graphicsQueue.Submit([], [], [commandBuffer], [], fence);
            _device.WaitForFence(fence, -1);
        }
        finally
        {
            if (fenceCreated)
                _device.DestroyFence(fence, null);
            if (stagingCreated)
                _allocator.DestroyBuffer(stagingBuffer, stagingAllocation);
        }
    }

    private void CreateNanoVdbPipeline()
    {
        VkDescriptorSetLayoutBinding binding = new()
        {
            Binding = 0,
            DescriptorType = VkDescriptorType.StorageBuffer,
            DescriptorCount = 1,
            StageFlags = VkShaderStageFlags.FragmentBit
        };
        _nanoVdbDescriptorSetLayout = _device.CreateDescriptorSetLayout(
            new VkDescriptorSetLayoutCreateInfo
            {
                BindingCount = 1,
                Bindings = &binding
            },
            null);
        _nanoVdbDescriptorSetLayoutCreated = true;

        VkDescriptorPoolSize poolSize = new()
        {
            Type = VkDescriptorType.StorageBuffer,
            DescriptorCount = 1
        };
        _nanoVdbDescriptorPool = _device.CreateDescriptorPool(
            new VkDescriptorPoolCreateInfo
            {
                MaxSets = 1,
                PoolSizeCount = 1,
                PoolSizes = &poolSize
            },
            null);
        _nanoVdbDescriptorPoolCreated = true;

        VkDescriptorSetLayout layoutHandle = _nanoVdbDescriptorSetLayout;
        VkDescriptorSet[] sets = new VkDescriptorSet[1];
        _device.AllocateDescriptorSets(
            new VkDescriptorSetAllocateInfo
            {
                DescriptorPool = _nanoVdbDescriptorPool,
                DescriptorSetCount = 1,
                SetLayouts = &layoutHandle
            },
            sets);
        _nanoVdbDescriptorSet = sets[0];

        VkDescriptorBufferInfo bufferInfo = new()
        {
            Buffer = _nanoVdbGridBuffer,
            Offset = ByteSize.Zero,
            Range = ByteSize.Of(_physicalDevice.GetProperties().Limits.MaxStorageBufferRange < 0
                ? 0
                : 1)
        };
        // The descriptor range is the actual uploaded grid size, not the device limit.
        using (Stream gridStream = typeof(VulkanTerrainRenderer).Assembly.GetManifestResourceStream(
                   "RimClone.Engine.ThirdParty.NanoVDB.PNanoVDB.h")
               ?? throw new InvalidOperationException("Embedded PNanoVDB.h is missing."))
        {
            _ = gridStream;
        }
        bufferInfo.Range = _nanoVdbGridBufferSize;

        VkWriteDescriptorSet write = new()
        {
            DstSet = _nanoVdbDescriptorSet,
            DstBinding = 0,
            DescriptorCount = 1,
            DescriptorType = VkDescriptorType.StorageBuffer,
            BufferInfo = &bufferInfo
        };
        _device.UpdateDescriptorSets([write], []);

        VkPushConstantRange pushRange = new()
        {
            StageFlags = VkShaderStageFlags.FragmentBit,
            Offset = (ByteSize32)0,
            Size = (ByteSize32)(sizeof(float) * 12)
        };
        VkDescriptorSetLayout pipelineLayoutHandle = _nanoVdbDescriptorSetLayout;
        _nanoVdbPipelineLayout = _device.CreatePipelineLayout(
            new VkPipelineLayoutCreateInfo
            {
                SetLayoutCount = 1,
                SetLayouts = &pipelineLayoutHandle,
                PushConstantRangeCount = 1,
                PushConstantRanges = &pushRange
            },
            null);
        _nanoVdbPipelineLayoutCreated = true;

        byte[] fragmentSource = BuildNanoVdbFragmentShader();
        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();

        VkShaderModule CompileShader(ReadOnlySpan<byte> source, ShaderKind kind)
        {
            using var spirv = compiler.Compile(
                source,
                kind,
                "nanovdb-volume"u8,
                "main"u8,
                options);
            return ShaderModuleExtensions.FromSpirv(
                _device,
                new ReadOnlySpan<byte>(spirv.GetBytes(), checked((int)spirv.GetLength())),
                null);
        }

        using var shaderStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(CompileShader(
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
                    ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(CompileShader(
                    fragmentSource,
                    ShaderKind.FragmentShader))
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

        _nanoVdbPipeline = _device.CreateGraphicsPipeline(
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
                Layout = _nanoVdbPipelineLayout,
                RenderPass = _renderPass,
                Subpass = 0
            },
            null);
        _nanoVdbPipelineCreated = true;
    }

    private ByteSize _nanoVdbGridBufferSize;

    private static byte[] BuildNanoVdbFragmentShader()
    {
        using Stream headerStream = typeof(VulkanTerrainRenderer).Assembly.GetManifestResourceStream(
            "RimClone.Engine.ThirdParty.NanoVDB.PNanoVDB.h")
            ?? throw new InvalidOperationException("Embedded PNanoVDB.h was not found.");
        byte[] header = new byte[checked((int)headerStream.Length)];
        headerStream.ReadExactly(header);

        using Stream fragmentStream = typeof(VulkanTerrainRenderer).Assembly.GetManifestResourceStream(
            "RimClone.Engine.Terrain.Shaders.NanoVdbRaymarch.frag")
            ?? throw new InvalidOperationException("Embedded NanoVdbRaymarch.frag was not found.");
        byte[] fragment = new byte[checked((int)fragmentStream.Length)];
        fragmentStream.ReadExactly(fragment);

        const string prefix =
            "#version 450\n" +
            "#extension GL_ARB_gpu_shader_fp64 : enable\n" +
            "#define PNANOVDB_GLSL\n" +
            "#define PNANOVDB_ADDRESS_32\n" +
            "layout(set=0,binding=0,std430) readonly buffer NanoVdbGridBuffer { uint pnanovdb_buf_data[]; };\n" +
            "layout(push_constant) uniform NanoVdbPush { vec4 camera; vec4 viewport; vec4 volume; } pc;\n" +
            "layout(location=0) out vec4 outColor;\n";
        byte[] prefixBytes = Encoding.UTF8.GetBytes(prefix);
        byte[] source = new byte[prefixBytes.Length + header.Length + fragment.Length];
        prefixBytes.CopyTo(source, 0);
        header.CopyTo(source, prefixBytes.Length);
        fragment.CopyTo(source, prefixBytes.Length + header.Length);
        return source;
    }

    private void DestroyNanoVdbResources()
    {
        _nanoVdbReady = false;
        if (_nanoVdbPipelineCreated)
        {
            _device.DestroyPipeline(_nanoVdbPipeline, null);
            _nanoVdbPipelineCreated = false;
        }
        if (_nanoVdbPipelineLayoutCreated)
        {
            _device.DestroyPipelineLayout(_nanoVdbPipelineLayout, null);
            _nanoVdbPipelineLayoutCreated = false;
        }
        if (_nanoVdbDescriptorPoolCreated)
        {
            _device.DestroyDescriptorPool(_nanoVdbDescriptorPool, null);
            _nanoVdbDescriptorPoolCreated = false;
        }
        if (_nanoVdbDescriptorSetLayoutCreated)
        {
            _device.DestroyDescriptorSetLayout(_nanoVdbDescriptorSetLayout, null);
            _nanoVdbDescriptorSetLayoutCreated = false;
        }
        if (_nanoVdbGridCreated)
        {
            _allocator.DestroyBuffer(_nanoVdbGridBuffer, _nanoVdbGridAllocation);
            _nanoVdbGridCreated = false;
        }

        _nanoVdbDescriptorSet = default;
        _nanoVdbGridBuffer = default;
        _nanoVdbGridAllocation = default;
        _nanoVdbGridBufferSize = default;
    }
}
