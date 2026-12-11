using System.Runtime.InteropServices;

using Brutal;
using Brutal.GlfwApi;
using Brutal.ImGuiApi;
using Brutal.ImGuiApi.Backends;
using Brutal.Memory;
using Brutal.Numerics;
using Brutal.ShaderCApi;
using Brutal.Strings;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;

using RimClone.Engine.Terrain;

namespace RimClone.Engine.Graphics;

/// <summary>
/// Vulkan renderer for immutable terrain surface packets. Each render tile owns
/// one persistent VMA vertex buffer; camera changes only update push constants.
/// A changed tile is uploaded into a replacement buffer before its old buffer
/// is released.
/// </summary>
internal sealed unsafe class VulkanTerrainRenderer : IDisposable
{
    private readonly Instance _instance;
    private readonly PhysicalDevice _physicalDevice;
    private readonly VkSurfaceKHR _surface;
    private readonly DeviceEx _device;
    private readonly Queue _graphicsQueue;
    private readonly VmaAllocator _allocator;

    private readonly VkSwapchainKHR _swapchain;
    private readonly VkFormat _colorFormat;
    private readonly VkExtent2D _extent;
    private readonly VkImage[] _swapchainImages;
    private readonly VkImageView[] _imageViews;
    private readonly VkFramebuffer[] _framebuffers;
    private readonly VkRenderPass _renderPass;

    private readonly VkImage _depthImage;
    private readonly VmaAllocation _depthAllocation;
    private readonly VkImageView _depthView;

    private readonly VkPipelineLayout _terrainPipelineLayout;
    private readonly VkPipeline _terrainPipeline;

    private readonly VkCommandPool _commandPool;
    private readonly CommandBuffer _commandBuffer;
    private readonly VkSemaphore _imageAvailable;
    private readonly VkSemaphore[] _renderFinished;
    private readonly VkFence _frameFence;

    private readonly Dictionary<TerrainChunkCoord, GpuChunk> _terrainChunks = new();
    private VkBuffer _sectionCapBuffer;
    private VmaAllocation _sectionCapAllocation;
    private int _sectionCapVertexCount;
    private long _sectionCapBytes;
    private ulong _sectionCapGeometryHash;
    private ulong _sectionCapPlaneHash;
    private long _gpuVertexCount;
    private long _gpuTriangleCount;
    private long _gpuVertexBytes;
    private bool _disposed;

    public DeviceEx Device => _device;
    public Queue GraphicsQueue => _graphicsQueue;
    public VkRenderPass RenderPass => _renderPass;
    public int MinImageCount { get; }
    public int ImageCount => _swapchainImages.Length;
    public int TerrainChunkCount => _terrainChunks.Count;
    public TerrainGpuStatistics GpuStatistics => new(
        _terrainChunks.Count,
        _gpuVertexCount,
        _gpuTriangleCount,
        _gpuVertexBytes,
        _sectionCapVertexCount,
        _sectionCapBytes);

    public VulkanTerrainRenderer(GlfwWindow window)
    {
        _ = Vulkan.GetInstanceProcAddr;

        var instanceExtensions = new HashSet<string>();
        VulkanHelpers.AddPlatformRequiredExtensions(instanceExtensions);

        var glfwExtensions = Glfw.GetRequiredInstanceExtensions(out var glfwExtensionCount);
        for (var i = 0; i < glfwExtensionCount; i++)
            instanceExtensions.Add(Utf8.GetString(glfwExtensions[i]));

        _instance = Vulkan.CreateInstance(
            new Instance.CreateInfo
            {
                AppInfo = new VkApplicationInfo
                {
                    ApiVersion = (int)VulkanHelpers.Api.VERSION_1_3
                },
                Flags = VulkanHelpers.GetPlatformRequiredInstanceCreateFlags(),
                EnabledExtensions = instanceExtensions,
                EnabledLayers = []
            });

        if (Glfw.CreateWindowSurface(_instance.VkHandle, window, out var surfaceHandle) != (int)VkResult.Success)
            throw new InvalidOperationException("GLFW failed to create the Vulkan surface.");

        _surface = new VkSurfaceKHR((nint)surfaceHandle);

        PhysicalDevice? selectedDevice = null;
        int selectedQueueFamily = -1;

        foreach (PhysicalDevice candidate in _instance.PhysicalDevices)
        {
            VkQueueFamilyProperties[] families =
                new VkQueueFamilyProperties[candidate.GetQueueFamilyProperties_Count()];
            candidate.GetQueueFamilyProperties_Write(families);

            for (int i = 0; i < families.Length; i++)
            {
                bool supportsGraphics =
                    (families[i].QueueFlags & VkQueueFlags.GraphicsBit) != 0;

                if (supportsGraphics && candidate.GetSurfaceSupportKHR(i, _surface))
                {
                    selectedDevice = candidate;
                    selectedQueueFamily = i;
                    break;
                }
            }

            if (selectedDevice is not null)
                break;
        }

        _physicalDevice = selectedDevice
            ?? throw new InvalidOperationException(
                "No Vulkan GPU supports both graphics and presentation.");

        var deviceExtensions = new HashSet<string>();
        VulkanHelpers.AddSwapchainExtensions(deviceExtensions);
        VulkanHelpers.AddMandatoryIfSupportedDeviceExtensions(deviceExtensions, _physicalDevice);

        float queuePriority = 1.0f;
        _device = _physicalDevice.CreateDevice(
            new DeviceEx.CreateInfo
            {
                Extensions = deviceExtensions,
                QueueCreateInfos =
                [
                    new VkDeviceQueueCreateInfo
                    {
                        QueueFamilyIndex = selectedQueueFamily,
                        QueueCount = 1,
                        QueuePriorities = &queuePriority
                    }
                ]
            });

        _graphicsQueue = _device.GetQueue(selectedQueueFamily, 0);

        _allocator = _device.CreateVmaAllocator(
            new VmaAllocatorCreateInfo
            {
                Instance = _instance,
                PhysicalDevice = _physicalDevice,
                Device = _device,
                VulkanApiVersion = (uint)VulkanHelpers.Api.VERSION_1_3
            });

        VkSurfaceCapabilitiesKHR capabilities =
            _physicalDevice.GetSurfaceCapabilitiesKHR(_surface);

        int imageCount = Math.Max(capabilities.MinImageCount, 2);
        if (capabilities.MaxImageCount > 0)
            imageCount = Math.Min(imageCount, capabilities.MaxImageCount);
        MinImageCount = imageCount;

        VkExtent2D extent = capabilities.CurrentExtent;
        if (extent.Width == -1 && extent.Height == -1)
        {
            extent = new VkExtent2D(
                Math.Clamp(window.FramebufferSize.X, capabilities.MinImageExtent.Width, capabilities.MaxImageExtent.Width),
                Math.Clamp(window.FramebufferSize.Y, capabilities.MinImageExtent.Height, capabilities.MaxImageExtent.Height));
        }

        _extent = extent;

        Span<VkSurfaceFormatKHR> surfaceFormats =
            stackalloc VkSurfaceFormatKHR[_physicalDevice.GetSurfaceFormatsKHR_Count(_surface)];
        _physicalDevice.GetSurfaceFormatsKHR_Write(_surface, surfaceFormats);
        if (surfaceFormats.IsEmpty)
            throw new InvalidOperationException("The Vulkan surface exposes no image formats.");

        VkSurfaceFormatKHR surfaceFormat = surfaceFormats[0];
        _colorFormat = surfaceFormat.Format;

        VkCompositeAlphaFlagsKHR[] alphaModes =
        [
            VkCompositeAlphaFlagsKHR.OpaqueBitKHR,
            VkCompositeAlphaFlagsKHR.PreMultipliedBitKHR,
            VkCompositeAlphaFlagsKHR.PostMultipliedBitKHR,
            VkCompositeAlphaFlagsKHR.InheritBitKHR
        ];
        VkCompositeAlphaFlagsKHR compositeAlpha =
            alphaModes.First(mode => (capabilities.SupportedCompositeAlpha & mode) != 0);

        _swapchain = _device.CreateSwapchainKHR(
            new VkSwapchainCreateInfoKHR
            {
                Surface = _surface,
                MinImageCount = imageCount,
                ImageFormat = _colorFormat,
                ImageColorSpace = surfaceFormat.ColorSpace,
                ImageExtent = _extent,
                ImageArrayLayers = 1,
                ImageUsage = VkImageUsageFlags.ColorAttachmentBit,
                ImageSharingMode = VkSharingMode.Exclusive,
                PreTransform = capabilities.CurrentTransform,
                CompositeAlpha = compositeAlpha,
                PresentMode = VkPresentModeKHR.FifoKHR,
                Clipped = true
            },
            null);

        _swapchainImages = new VkImage[_device.GetSwapchainImagesKHR_Count(_swapchain)];
        _device.GetSwapchainImagesKHR_Write(_swapchain, _swapchainImages);

        VkImageSubresourceRange colorRange = new()
        {
            AspectMask = VkImageAspectFlags.ColorBit,
            LevelCount = 1,
            LayerCount = 1
        };

        _imageViews = new VkImageView[_swapchainImages.Length];
        for (int i = 0; i < _swapchainImages.Length; i++)
        {
            _imageViews[i] = _device.CreateImageView(
                new VkImageViewCreateInfo
                {
                    Image = _swapchainImages[i],
                    ViewType = VkImageViewType._2D,
                    Format = _colorFormat,
                    SubresourceRange = colorRange
                },
                null);
        }

        (_depthImage, _depthAllocation, _depthView) = CreateDepthResources();
        _renderPass = CreateRenderPass();
        _framebuffers = CreateFramebuffers();

        _terrainPipelineLayout = CreateTerrainPipelineLayout();
        _terrainPipeline = CreateTerrainPipeline();

        _commandPool = _device.CreateCommandPool(
            new VkCommandPoolCreateInfo
            {
                QueueFamilyIndex = selectedQueueFamily,
                Flags = VkCommandPoolCreateFlags.ResetCommandBufferBit
            },
            null);

        _commandBuffer = _device.AllocateCommandBuffer(
            new VkCommandBufferAllocateInfo
            {
                CommandPool = _commandPool,
                Level = VkCommandBufferLevel.Primary
            });

        _imageAvailable = _device.CreateSemaphore(new VkSemaphoreCreateInfo(), null);
        _renderFinished = new VkSemaphore[_swapchainImages.Length];
        for (int i = 0; i < _renderFinished.Length; i++)
            _renderFinished[i] = _device.CreateSemaphore(new VkSemaphoreCreateInfo(), null);

        _frameFence = _device.CreateFence(VkFenceCreateFlags.SignaledBit, null);
    }

    private (VkImage Image, VmaAllocation Allocation, VkImageView View) CreateDepthResources()
    {
        VkImageCreateInfo imageInfo = new()
        {
            ImageType = VkImageType._2D,
            Format = VkFormat.D32SFloat,
            Extent = new VkExtent3D
            {
                Width = _extent.Width,
                Height = _extent.Height,
                Depth = 1
            },
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = VkSampleCountFlags._1Bit,
            Tiling = VkImageTiling.Optimal,
            Usage = VkImageUsageFlags.DepthStencilAttachmentBit,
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
            throw new InvalidOperationException($"VMA depth image allocation failed: {result}.");

        VkImageSubresourceRange range = new()
        {
            AspectMask = VkImageAspectFlags.DepthBit,
            LevelCount = 1,
            LayerCount = 1
        };

        VkImageView view = _device.CreateImageView(
            new VkImageViewCreateInfo
            {
                Image = image,
                ViewType = VkImageViewType._2D,
                Format = VkFormat.D32SFloat,
                SubresourceRange = range
            },
            null);

        return (image, allocation, view);
    }

    private VkRenderPass CreateRenderPass()
    {
        VkAttachmentDescription* attachments = stackalloc VkAttachmentDescription[2];

        attachments[0] = new VkAttachmentDescription
        {
            Format = _colorFormat,
            Samples = VkSampleCountFlags._1Bit,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.Store,
            StencilLoadOp = VkAttachmentLoadOp.DontCare,
            StencilStoreOp = VkAttachmentStoreOp.DontCare,
            InitialLayout = VkImageLayout.Undefined,
            FinalLayout = VkImageLayout.PresentSrcKHR
        };

        attachments[1] = new VkAttachmentDescription
        {
            Format = VkFormat.D32SFloat,
            Samples = VkSampleCountFlags._1Bit,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.DontCare,
            StencilLoadOp = VkAttachmentLoadOp.DontCare,
            StencilStoreOp = VkAttachmentStoreOp.DontCare,
            InitialLayout = VkImageLayout.Undefined,
            FinalLayout = VkImageLayout.DepthStencilAttachmentOptimal
        };

        VkAttachmentReference colorReference = new()
        {
            Attachment = 0,
            Layout = VkImageLayout.ColorAttachmentOptimal
        };

        VkAttachmentReference depthReference = new()
        {
            Attachment = 1,
            Layout = VkImageLayout.DepthStencilAttachmentOptimal
        };

        VkSubpassDescription subpass = new()
        {
            PipelineBindPoint = VkPipelineBindPoint.Graphics,
            ColorAttachmentCount = 1,
            ColorAttachments = &colorReference,
            DepthStencilAttachment = &depthReference
        };

        VkSubpassDependency dependency = new()
        {
            SrcSubpass = VK.SUBPASS_EXTERNAL,
            DstSubpass = 0,
            SrcStageMask =
                VkPipelineStageFlags.ColorAttachmentOutputBit |
                VkPipelineStageFlags.EarlyFragmentTestsBit,
            DstStageMask =
                VkPipelineStageFlags.ColorAttachmentOutputBit |
                VkPipelineStageFlags.EarlyFragmentTestsBit,
            SrcAccessMask = VkAccessFlags.None,
            DstAccessMask =
                VkAccessFlags.ColorAttachmentWriteBit |
                VkAccessFlags.DepthStencilAttachmentWriteBit,
            DependencyFlags = VkDependencyFlags.None
        };

        return _device.CreateRenderPass(
            new VkRenderPassCreateInfo
            {
                AttachmentCount = 2,
                Attachments = attachments,
                SubpassCount = 1,
                Subpasses = &subpass,
                DependencyCount = 1,
                Dependencies = &dependency
            },
            null);
    }

    private VkFramebuffer[] CreateFramebuffers()
    {
        VkFramebuffer[] framebuffers = new VkFramebuffer[_imageViews.Length];
        VkImageView* attachments = stackalloc VkImageView[2];
        attachments[1] = _depthView;

        for (int i = 0; i < framebuffers.Length; i++)
        {
            attachments[0] = _imageViews[i];
            framebuffers[i] = _device.CreateFramebuffer(
                new VkFramebufferCreateInfo
                {
                    RenderPass = _renderPass,
                    AttachmentCount = 2,
                    Attachments = attachments,
                    Width = _extent.Width,
                    Height = _extent.Height,
                    Layers = 1
                },
                null);
        }

        return framebuffers;
    }

    private VkPipelineLayout CreateTerrainPipelineLayout()
    {
        Span<VkPushConstantRange> ranges =
        [
            new VkPushConstantRange
            {
                StageFlags = VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                Offset = (ByteSize32)0,
                Size = (ByteSize32)(sizeof(float) * 24)
            }
        ];

        return _device.CreatePipelineLayout([], ranges, null);
    }

    private VkPipeline CreateTerrainPipeline()
    {
        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();

        VkShaderModule CompileShader(ReadOnlySpan<byte> source, ShaderKind kind)
        {
            using var spirv = compiler.Compile(
                source, kind, "terrain"u8, "main"u8, options);

            return ShaderModuleExtensions.FromSpirv(
                _device,
                new ReadOnlySpan<byte>(spirv.GetBytes(), (int)spirv.GetLength()),
                null);
        }

        using var shaderStages = new ShaderStages(
            _device,
            [
                Presets.ShaderStage.Vertex(
                    CompileShader(
                        """
                        #version 450

                        layout(location = 0) in vec3 inPosition;
                        layout(location = 1) in vec3 inNormal;
                        layout(location = 2) in vec3 inColor;
                        layout(location = 3) in float inSurfaceKind;
                        layout(location = 0) out vec3 color;
                        layout(location = 1) out vec3 worldPosition;
                        layout(location = 2) flat out float surfaceKind;

                        layout(push_constant) uniform ScenePush
                        {
                            float yaw;
                            float pitch;
                            float cameraDistance;
                            float aspectRatio;
                            layout(offset = 16) vec4 cameraTarget;
                            layout(offset = 32) vec4 terrainColor;
                            layout(offset = 48) vec4 clipPlane;
                            layout(offset = 64) vec4 clipControl;
                            layout(offset = 80) vec4 cutColor;
                        } scene;

                        void main()
                        {
                            worldPosition = inPosition;
                            surfaceKind = inSurfaceKind;
                            vec3 relativePosition = inPosition - scene.cameraTarget.xyz;

                            float cy = cos(scene.yaw);
                            float sy = sin(scene.yaw);
                            vec3 yawPosition = vec3(
                                relativePosition.x * cy + relativePosition.z * sy,
                                relativePosition.y,
                                -relativePosition.x * sy + relativePosition.z * cy
                            );

                            float cp = cos(scene.pitch);
                            float sp = sin(scene.pitch);
                            float viewY = yawPosition.y * cp + yawPosition.z * sp;
                            float viewZ = -yawPosition.y * sp + yawPosition.z * cp;

                            float depth = max(scene.cameraDistance - viewZ, 0.1);
                            float focal = 2.25;
                            float nearPlane = 0.1;
                            float farPlane = 12000.0;

                            gl_Position = vec4(
                                yawPosition.x * focal / scene.aspectRatio,
                                viewY * focal,
                                ((depth - nearPlane) / (farPlane - nearPlane)) * depth,
                                depth
                            );

                            vec3 yawNormal = vec3(
                                inNormal.x * cy + inNormal.z * sy,
                                inNormal.y,
                                -inNormal.x * sy + inNormal.z * cy
                            );
                            vec3 rotatedNormal = vec3(
                                yawNormal.x,
                                yawNormal.y * cp + yawNormal.z * sp,
                                -yawNormal.y * sp + yawNormal.z * cp
                            );

                            vec3 lightDirection = normalize(vec3(-0.45, 0.82, 0.35));
                            float diffuse = max(dot(normalize(rotatedNormal), lightDirection), 0.0);
                            color = scene.terrainColor.rgb * inColor.rgb * (0.70 + diffuse * 0.58);
                        }
                        """u8,
                        ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(
                    CompileShader(
                        """
                        #version 450

                        layout(location = 0) in vec3 color;
                        layout(location = 1) in vec3 worldPosition;
                        layout(location = 2) flat in float surfaceKind;
                        layout(location = 0) out vec4 outColor;

                        layout(push_constant) uniform ScenePush
                        {
                            float yaw;
                            float pitch;
                            float cameraDistance;
                            float aspectRatio;
                            layout(offset = 16) vec4 cameraTarget;
                            layout(offset = 32) vec4 terrainColor;
                            layout(offset = 48) vec4 clipPlane;
                            layout(offset = 64) vec4 clipControl;
                            layout(offset = 80) vec4 cutColor;
                        } scene;

                        void main()
                        {
                            if (scene.clipControl.x > 0.5 &&
                                dot(scene.clipPlane.xyz, worldPosition) - scene.clipPlane.w < -0.001)
                                discard;

                            vec3 finalColor = color;
                            if (surfaceKind > 0.5)
                            {
                                float stripe = step(
                                    0.5,
                                    fract((worldPosition.x + worldPosition.z * 0.71 + worldPosition.y * 0.37) * 1.2));
                                finalColor = scene.cutColor.rgb * mix(0.72, 1.08, stripe);
                            }

                            outColor = vec4(finalColor, 1.0);
                        }
                        """u8,
                        ShaderKind.FragmentShader))
            ],
            null);

        var vertexInput = new VertexInput(1, 4)
            .AddBindingWithAttributes<TerrainGpuVertex>(0, 0, VkVertexInputRate.Vertex);

        var viewport = new VkViewport
        {
            Width = _extent.Width,
            Height = _extent.Height,
            MinDepth = 0.0f,
            MaxDepth = 1.0f
        };

        var scissor = new VkRect2D(_extent);
        var viewportState = new VkPipelineViewportStateCreateInfo
        {
            ViewportCount = 1,
            Viewports = &viewport,
            ScissorCount = 1,
            Scissors = &scissor
        };

        VkPipelineDepthStencilStateCreateInfo depthStencilState = new()
        {
            DepthTestEnable = true,
            DepthWriteEnable = true,
            DepthCompareOp = VkCompareOp.LessOrEqual,
            DepthBoundsTestEnable = false,
            StencilTestEnable = false
        };

        return _device.CreateGraphicsPipeline(
            VkPipelineCache.NullHandle,
            new VkGraphicsPipelineCreateInfo
            {
                StageCount = shaderStages.Count,
                Stages = shaderStages,
                VertexInputState = vertexInput,
                InputAssemblyState = Presets.InputAssembly.TriangleList,
                ViewportState = &viewportState,
                RasterizationState = Presets.Rasterization.Fill.CullNone,
                MultisampleState = Presets.Multisample.None,
                DepthStencilState = &depthStencilState,
                ColorBlendState = Presets.BlendState.BlendNone,
                Layout = _terrainPipelineLayout,
                RenderPass = _renderPass,
                Subpass = 0
            },
            null);
    }

    public void UploadTerrainChunk(TerrainSurfacePacket packet)
    {
        ArgumentNullException.ThrowIfNull(packet);

        if (_terrainChunks.TryGetValue(packet.Chunk, out GpuChunk? previous) &&
            previous.GeometryHash == packet.GeometryHash)
            return;

        TerrainGpuMeshData mesh = TerrainGpuMeshAdapter.Build(packet);
        if (mesh.Vertices.Length == 0)
        {
            RemoveTerrainChunk(packet.Chunk);
            return;
        }

        ByteSize vertexSize = ByteSize.Of(mesh.Vertices);
        VkResult result = _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = vertexSize,
                Usage = VkBufferUsageFlags.VertexBufferBit
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags =
                    VmaAllocationCreateFlags.HostAccessSequentialWriteBit |
                    VmaAllocationCreateFlags.MappedBit
            },
            out VkBuffer newBuffer,
            out VmaAllocation newAllocation,
            out VmaAllocationInfo allocationInfo);

        if (result != VkResult.Success)
            throw new InvalidOperationException($"VMA terrain vertex allocation failed: {result}.");

        mesh.Vertices.AsSpan().CopyTo(
            new Span<TerrainGpuVertex>((void*)allocationInfo.PMappedData, mesh.Vertices.Length));

        _allocator.FlushAllocation(newAllocation, ByteSize.Zero, vertexSize);

        // Build and upload the replacement first. Wait only for the previous
        // submitted frame before releasing the buffer it may still reference.
        _device.WaitForFence(_frameFence, -1);

        if (previous is not null)
        {
            _allocator.DestroyBuffer(previous.Buffer, previous.Allocation);
            _gpuVertexCount -= previous.VertexCount;
            _gpuTriangleCount -= previous.TriangleCount;
            _gpuVertexBytes -= previous.VertexBytes;
        }

        long newVertexBytes = (long)vertexSize.Bytes;
        _terrainChunks[packet.Chunk] = new GpuChunk(
            newBuffer,
            newAllocation,
            mesh.DrawRanges,
            packet.GeometryHash,
            mesh.Vertices.Length,
            newVertexBytes,
            packet.TriangleCount);

        _gpuVertexCount += mesh.Vertices.Length;
        _gpuTriangleCount += packet.TriangleCount;
        _gpuVertexBytes += newVertexBytes;
    }

    public void RemoveTerrainChunk(TerrainChunkCoord coordinate)
    {
        if (!_terrainChunks.Remove(coordinate, out GpuChunk? chunk))
            return;

        _device.WaitForFence(_frameFence, -1);
        _allocator.DestroyBuffer(chunk.Buffer, chunk.Allocation);
        _gpuVertexCount -= chunk.VertexCount;
        _gpuTriangleCount -= chunk.TriangleCount;
        _gpuVertexBytes -= chunk.VertexBytes;
    }
    
    public void SetSectionCap(TerrainGpuMeshData mesh)
    {
        ArgumentNullException.ThrowIfNull(mesh);

        if (mesh.Vertices.Length == 0)
        {
            ClearSectionCap();
            return;
        }

        if (_sectionCapVertexCount > 0 &&
            _sectionCapGeometryHash == mesh.GeometryHash)
            return;

        ByteSize vertexSize = ByteSize.Of(mesh.Vertices);
        VkResult result = _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = vertexSize,
                Usage = VkBufferUsageFlags.VertexBufferBit
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags =
                    VmaAllocationCreateFlags.HostAccessSequentialWriteBit |
                    VmaAllocationCreateFlags.MappedBit
            },
            out VkBuffer newBuffer,
            out VmaAllocation newAllocation,
            out VmaAllocationInfo allocationInfo);

        if (result != VkResult.Success)
            throw new InvalidOperationException($"VMA section-cap allocation failed: {result}.");

        mesh.Vertices.AsSpan().CopyTo(
            new Span<TerrainGpuVertex>((void*)allocationInfo.PMappedData, mesh.Vertices.Length));
        _allocator.FlushAllocation(newAllocation, ByteSize.Zero, vertexSize);

        _device.WaitForFence(_frameFence, -1);
        if (_sectionCapVertexCount > 0)
            _allocator.DestroyBuffer(_sectionCapBuffer, _sectionCapAllocation);

        _sectionCapBuffer = newBuffer;
        _sectionCapAllocation = newAllocation;
        _sectionCapVertexCount = mesh.Vertices.Length;
        _sectionCapBytes = (long)vertexSize.Bytes;
        _sectionCapGeometryHash = mesh.GeometryHash;
        _sectionCapPlaneHash = mesh.SectionPlaneHash;
    }

    public void ClearSectionCap()
    {
        if (_sectionCapVertexCount == 0)
            return;

        _device.WaitForFence(_frameFence, -1);
        _allocator.DestroyBuffer(_sectionCapBuffer, _sectionCapAllocation);
        _sectionCapBuffer = default;
        _sectionCapAllocation = default;
        _sectionCapVertexCount = 0;
        _sectionCapBytes = 0;
        _sectionCapGeometryHash = 0;
        _sectionCapPlaneHash = 0;
    }

    public void RenderFrame(
        float yaw,
        float pitch,
        float cameraDistance,
        float aspectRatio,
        float3 cameraTarget,
        bool showOverview,
        float3 terrainColor,
        float4 backgroundColor,
        TerrainSectionPlane sectionPlane,
        bool sectionPlaneEnabled,
        float3 cutColor,
        VulkanBackend guiBackend,
        ImDrawDataPtr drawData)
    {
        _device.WaitForFence(_frameFence, -1);
        _device.ResetFences([_frameFence]);

        _device.AcquireNextImageKHR(
            _swapchain,
            -1,
            _imageAvailable,
            VkFence.NullHandle,
            out int imageIndex);

        _commandBuffer.Reset();
        _commandBuffer.Begin(new VkCommandBufferBeginInfo
        {
            Flags = VkCommandBufferUsageFlags.OneTimeSubmitBit
        });

        VkClearValue* clearValues = stackalloc VkClearValue[2];
        clearValues[0] = new VkClearColorValue
        {
            Float32 = backgroundColor
        };
        clearValues[1] = new VkClearDepthStencilValue
        {
            Depth = 1.0f,
            Stencil = 0
        };

        _commandBuffer.BeginRenderPass(
            new VkRenderPassBeginInfo
            {
                RenderPass = _renderPass,
                Framebuffer = _framebuffers[imageIndex],
                RenderArea = new VkRect2D(_extent),
                ClearValueCount = 2,
                ClearValues = clearValues
            },
            VkSubpassContents.Inline);

        Span<float> scenePushConstants = stackalloc float[24]
        {
            yaw,
            pitch,
            cameraDistance,
            aspectRatio,
            cameraTarget.X,
            cameraTarget.Y,
            cameraTarget.Z,
            0f,
            terrainColor.X,
            terrainColor.Y,
            terrainColor.Z,
            1f,
            sectionPlane.Normal.X,
            sectionPlane.Normal.Y,
            sectionPlane.Normal.Z,
            sectionPlane.Distance,
            sectionPlaneEnabled ? 1f : 0f,
            0f,
            0f,
            0f,
            cutColor.X,
            cutColor.Y,
            cutColor.Z,
            1f
        };

        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _terrainPipeline);
        _commandBuffer.PushConstants(
            _terrainPipelineLayout,
            VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
            0,
            MemoryMarshal.AsBytes(scenePushConstants));

        foreach ((TerrainChunkCoord coordinate, GpuChunk chunk) in _terrainChunks)
        {
            bool isOverview = coordinate.X < 0;
            if (isOverview != showOverview)
                continue;

            _commandBuffer.BindVertexBuffers(
                0,
                [chunk.Buffer],
                [new ByteSize64(0)]);

            foreach (TerrainDrawRange range in chunk.DrawRanges)
                _commandBuffer.Draw(range.VertexCount, 1, range.FirstVertex, 0);
        }

        if (!showOverview &&
            sectionPlaneEnabled &&
            _sectionCapVertexCount > 0 &&
            _sectionCapPlaneHash == sectionPlane.Hash)
        {
            _commandBuffer.BindVertexBuffers(
                0,
                [_sectionCapBuffer],
                [new ByteSize64(0)]);
            _commandBuffer.Draw(_sectionCapVertexCount, 1, 0, 0);
        }

        guiBackend.RenderDrawData(drawData, _commandBuffer);

        _commandBuffer.EndRenderPass();
        _commandBuffer.End();

        VkSemaphore signalSemaphore = _renderFinished[imageIndex];
        _graphicsQueue.Submit(
            [_imageAvailable],
            [VkPipelineStageFlags.ColorAttachmentOutputBit],
            [_commandBuffer],
            [signalSemaphore],
            _frameFence);

        int presentIndex = imageIndex;
        VkSwapchainKHR swapchain = _swapchain;
        _graphicsQueue.PresentKHR(
            new VkPresentInfoKHR
            {
                WaitSemaphoreCount = 1,
                WaitSemaphores = &signalSemaphore,
                SwapchainCount = 1,
                Swapchains = &swapchain,
                ImageIndices = &presentIndex
            });
    }

    public void WaitIdle() => _device.WaitIdle();

    public void Dispose()
    {
        if (_disposed)
            return;

        _device.WaitIdle();

        foreach (GpuChunk chunk in _terrainChunks.Values)
            _allocator.DestroyBuffer(chunk.Buffer, chunk.Allocation);
        _terrainChunks.Clear();

        if (_sectionCapVertexCount > 0)
            _allocator.DestroyBuffer(_sectionCapBuffer, _sectionCapAllocation);

        _device.DestroyFence(_frameFence, null);
        _device.DestroySemaphore(_imageAvailable, null);
        foreach (VkSemaphore semaphore in _renderFinished)
            _device.DestroySemaphore(semaphore, null);

        _device.DestroyCommandPool(_commandPool, null);

        _device.DestroyPipeline(_terrainPipeline, null);
        _device.DestroyPipelineLayout(_terrainPipelineLayout, null);

        foreach (VkFramebuffer framebuffer in _framebuffers)
            _device.DestroyFramebuffer(framebuffer, null);

        _device.DestroyRenderPass(_renderPass, null);

        foreach (VkImageView imageView in _imageViews)
            _device.DestroyImageView(imageView, null);

        _device.DestroyImageView(_depthView, null);
        _allocator.DestroyImage(_depthImage, _depthAllocation);

        _device.DestroySwapchainKHR(_swapchain, null);
        _instance.DestroySurfaceKHR(_surface, null);

        _device.DestroyVmaAllocator(_allocator);
        _device.Dispose();
        _instance.Dispose();

        _disposed = true;
    }

    private sealed class GpuChunk
    {
        public VkBuffer Buffer { get; }
        public VmaAllocation Allocation { get; }
        public TerrainDrawRange[] DrawRanges { get; }
        public ulong GeometryHash { get; }
        public int VertexCount { get; }
        public long VertexBytes { get; }
        public int TriangleCount { get; }

        public GpuChunk(
            VkBuffer buffer,
            VmaAllocation allocation,
            TerrainDrawRange[] drawRanges,
            ulong geometryHash,
            int vertexCount,
            long vertexBytes,
            int triangleCount)
        {
            Buffer = buffer;
            Allocation = allocation;
            DrawRanges = drawRanges;
            GeometryHash = geometryHash;
            VertexCount = vertexCount;
            VertexBytes = vertexBytes;
            TriangleCount = triangleCount;
        }
    }
}
