using System.Runtime.InteropServices;

using Brutal;
using Brutal.GlfwApi;
using Brutal.Memory;
using Brutal.Numerics;
using Brutal.ShaderCApi;
using Brutal.Strings;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;
using Brutal.ImGuiApi;
using Brutal.ImGuiApi.Backends;

namespace RimClone.Engine.Graphics;

internal sealed unsafe class VulkanTriangleRenderer : IDisposable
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

    private readonly VkBuffer _vertexBuffer;
    private readonly VmaAllocation _vertexAllocation;
    private readonly VkPipelineLayout _trianglePipelineLayout;
    private readonly VkPipeline _trianglePipeline;

    private readonly VkCommandPool _commandPool;
    private readonly CommandBuffer _commandBuffer;
    private readonly VkSemaphore _imageAvailable;
    private readonly VkSemaphore[] _renderFinished;
    private readonly VkFence _frameFence;

    private bool _disposed;

    public DeviceEx Device => _device;
    public Queue GraphicsQueue => _graphicsQueue;
    public VkRenderPass RenderPass => _renderPass;
    public int MinImageCount { get; }
    public int ImageCount => _swapchainImages.Length;

    public VulkanTriangleRenderer(GlfwWindow window)
    {
        // Load BRUTAL's Vulkan loader before asking GLFW to create a Vulkan surface.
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
        var selectedQueueFamily = -1;

        foreach (var candidate in _instance.PhysicalDevices)
        {
            var families = new VkQueueFamilyProperties[candidate.GetQueueFamilyProperties_Count()];
            candidate.GetQueueFamilyProperties_Write(families);

            for (var i = 0; i < families.Length; i++)
            {
                var supportsGraphics = (families[i].QueueFlags & VkQueueFlags.GraphicsBit) != 0;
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
            ?? throw new InvalidOperationException("No Vulkan GPU supports both graphics and presentation.");

        var deviceExtensions = new HashSet<string>();
        VulkanHelpers.AddSwapchainExtensions(deviceExtensions);
        VulkanHelpers.AddMandatoryIfSupportedDeviceExtensions(deviceExtensions, _physicalDevice);

        var queuePriority = 1.0f;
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

        var capabilities = _physicalDevice.GetSurfaceCapabilitiesKHR(_surface);

        var imageCount = Math.Max(capabilities.MinImageCount, 2);
        if (capabilities.MaxImageCount > 0)
            imageCount = Math.Min(imageCount, capabilities.MaxImageCount);
        MinImageCount = imageCount;

        var extent = capabilities.CurrentExtent;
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

        var surfaceFormat = surfaceFormats[0];
        _colorFormat = surfaceFormat.Format;

        VkCompositeAlphaFlagsKHR[] alphaModes =
        [
            VkCompositeAlphaFlagsKHR.OpaqueBitKHR,
            VkCompositeAlphaFlagsKHR.PreMultipliedBitKHR,
            VkCompositeAlphaFlagsKHR.PostMultipliedBitKHR,
            VkCompositeAlphaFlagsKHR.InheritBitKHR
        ];
        var compositeAlpha = alphaModes.First(mode => (capabilities.SupportedCompositeAlpha & mode) != 0);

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

        var colorRange = new VkImageSubresourceRange
        {
            AspectMask = VkImageAspectFlags.ColorBit,
            LevelCount = 1,
            LayerCount = 1
        };

        _imageViews = new VkImageView[_swapchainImages.Length];
        for (var i = 0; i < _swapchainImages.Length; i++)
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

        _renderPass = CreateRenderPass();
        _framebuffers = CreateFramebuffers();

        (_vertexBuffer, _vertexAllocation) = CreateVertexBuffer();
        _trianglePipelineLayout = CreateTrianglePipelineLayout();
        _trianglePipeline = CreateTrianglePipeline();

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
        for (var i = 0; i < _renderFinished.Length; i++)
            _renderFinished[i] = _device.CreateSemaphore(new VkSemaphoreCreateInfo(), null);

        _frameFence = _device.CreateFence(VkFenceCreateFlags.SignaledBit, null);
    }

    private VkRenderPass CreateRenderPass()
    {
        var attachment = new VkAttachmentDescription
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

        var colorReference = new VkAttachmentReference
        {
            Attachment = 0,
            Layout = VkImageLayout.ColorAttachmentOptimal
        };

        var subpass = new VkSubpassDescription
        {
            PipelineBindPoint = VkPipelineBindPoint.Graphics,
            ColorAttachmentCount = 1,
            ColorAttachments = &colorReference
        };

        var dependency = new VkSubpassDependency
        {
            SrcSubpass = VK.SUBPASS_EXTERNAL,
            DstSubpass = 0,
            SrcStageMask = VkPipelineStageFlags.ColorAttachmentOutputBit,
            DstStageMask = VkPipelineStageFlags.ColorAttachmentOutputBit,
            SrcAccessMask = VkAccessFlags.None,
            DstAccessMask = VkAccessFlags.ColorAttachmentWriteBit,
            DependencyFlags = VkDependencyFlags.None
        };

        return _device.CreateRenderPass(
            new VkRenderPassCreateInfo
            {
                AttachmentCount = 1,
                Attachments = &attachment,
                SubpassCount = 1,
                Subpasses = &subpass,
                DependencyCount = 1,
                Dependencies = &dependency
            },
            null);
    }

    private VkFramebuffer[] CreateFramebuffers()
    {
        var framebuffers = new VkFramebuffer[_imageViews.Length];

        for (var i = 0; i < framebuffers.Length; i++)
        {
            var attachment = _imageViews[i];
            framebuffers[i] = _device.CreateFramebuffer(
                new VkFramebufferCreateInfo
                {
                    RenderPass = _renderPass,
                    AttachmentCount = 1,
                    Attachments = &attachment,
                    Width = _extent.Width,
                    Height = _extent.Height,
                    Layers = 1
                },
                null);
        }

        return framebuffers;
    }

    private (VkBuffer Buffer, VmaAllocation Allocation) CreateVertexBuffer()
    {
        ReadOnlySpan<Vertex> vertices =
        [
            new(new float3(-0.90f, -0.72f, -0.20f), new float3(0.95f, 0.26f, 0.20f)),
            new(new float3( 0.90f, -0.72f,  0.20f), new float3(0.20f, 0.78f, 0.92f)),
            new(new float3( 0.00f,  0.86f,  0.00f), new float3(0.98f, 0.82f, 0.25f))
        ];

        var vertexSize = ByteSize.Of(vertices);

        _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = vertexSize,
                Usage = VkBufferUsageFlags.VertexBufferBit
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessSequentialWriteBit | VmaAllocationCreateFlags.MappedBit
            },
            out var buffer,
            out var allocation,
            out var allocationInfo);

        vertices.CopyTo(new Span<Vertex>((void*)allocationInfo.PMappedData, vertices.Length));
        _allocator.FlushAllocation(allocation, ByteSize.Zero, vertexSize);

        return (buffer, allocation);
    }

    private VkPipelineLayout CreateTrianglePipelineLayout()
    {
        Span<VkPushConstantRange> ranges =
        [
            new VkPushConstantRange
            {
                StageFlags = VkShaderStageFlags.VertexBit,
                Offset = (ByteSize32)0,
                Size = (ByteSize32)(sizeof(float) * 2)
            }
        ];

        return _device.CreatePipelineLayout([], ranges, null);
    }

    private VkPipeline CreateTrianglePipeline()
    {
        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();

        VkShaderModule CompileShader(ReadOnlySpan<byte> source, ShaderKind kind)
        {
            using var spirv = compiler.Compile(source, kind, "triangle"u8, "main"u8, options);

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
                        layout(location = 1) in vec3 inColor;
                        layout(location = 0) out vec3 color;

                        layout(push_constant) uniform ScenePush
                        {
                            float angle;
                            float cameraDistance;
                        } scene;

                        void main()
                        {
                            float c = cos(scene.angle);
                            float s = sin(scene.angle);

                            vec3 p = vec3(
                                inPosition.x * c + inPosition.z * s,
                                inPosition.y,
                                -inPosition.x * s + inPosition.z * c
                            );

                            float depth = max(scene.cameraDistance + p.z, 0.1);
                            float perspective = 2.2 / depth;

                            gl_Position = vec4(
                                p.x * perspective,
                                p.y * perspective,
                                0.5 + p.z * 0.08,
                                1.0
                            );

                            color = inColor;
                        }
                        """u8,
                        ShaderKind.VertexShader)),
                Presets.ShaderStage.Fragment(
                    CompileShader(
                        """
                        #version 450

                        layout(location = 0) in vec3 color;
                        layout(location = 0) out vec4 outColor;

                        void main()
                        {
                            outColor = vec4(color, 1.0);
                        }
                        """u8,
                        ShaderKind.FragmentShader))
            ],
            null);

        var vertexInput = new VertexInput(1, 2)
            .AddBindingWithAttributes<Vertex>(0, 0, VkVertexInputRate.Vertex);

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
                ColorBlendState = Presets.BlendState.BlendNone,
                Layout = _trianglePipelineLayout,
                RenderPass = _renderPass,
                Subpass = 0
            },
            null);
    }

    public void RenderFrame(
        float rotation,
        float cameraDistance,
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
            out var imageIndex);

        _commandBuffer.Reset();
        _commandBuffer.Begin(new VkCommandBufferBeginInfo
        {
            Flags = VkCommandBufferUsageFlags.OneTimeSubmitBit
        });

        VkClearValue clearValue = new VkClearColorValue
        {
            Float32 = new float4(0.025f, 0.032f, 0.045f, 1.0f)
        };

        _commandBuffer.BeginRenderPass(
            new VkRenderPassBeginInfo
            {
                RenderPass = _renderPass,
                Framebuffer = _framebuffers[imageIndex],
                RenderArea = new VkRect2D(_extent),
                ClearValueCount = 1,
                ClearValues = &clearValue
            },
            VkSubpassContents.Inline);

        Span<float> scenePushConstants = stackalloc float[2]
        {
            rotation,
            cameraDistance
        };

        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _trianglePipeline);
        _commandBuffer.BindVertexBuffers(0, [_vertexBuffer], [new ByteSize64(0)]);
        _commandBuffer.PushConstants(
            _trianglePipelineLayout,
            VkShaderStageFlags.VertexBit,
            0,
            MemoryMarshal.AsBytes(scenePushConstants));
        _commandBuffer.Draw(3, 1, 0, 0);

        guiBackend.RenderDrawData(drawData, _commandBuffer);

        _commandBuffer.EndRenderPass();
        _commandBuffer.End();

        var signalSemaphore = _renderFinished[imageIndex];
        _graphicsQueue.Submit(
            [_imageAvailable],
            [VkPipelineStageFlags.ColorAttachmentOutputBit],
            [_commandBuffer],
            [signalSemaphore],
            _frameFence);

        var presentIndex = imageIndex;
        var swapchain = _swapchain;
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

    public void WaitIdle()
    {
        _device.WaitIdle();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _device.WaitIdle();

        _allocator.DestroyBuffer(_vertexBuffer, _vertexAllocation);
        _device.DestroyVmaAllocator(_allocator);

        _device.DestroyFence(_frameFence, null);
        _device.DestroySemaphore(_imageAvailable, null);
        foreach (var semaphore in _renderFinished)
            _device.DestroySemaphore(semaphore, null);

        _device.DestroyCommandPool(_commandPool, null);

        _device.DestroyPipeline(_trianglePipeline, null);
        _device.DestroyPipelineLayout(_trianglePipelineLayout, null);

        foreach (var framebuffer in _framebuffers)
            _device.DestroyFramebuffer(framebuffer, null);

        _device.DestroyRenderPass(_renderPass, null);

        foreach (var imageView in _imageViews)
            _device.DestroyImageView(imageView, null);

        _device.DestroySwapchainKHR(_swapchain, null);
        _instance.DestroySurfaceKHR(_surface, null);

        _device.Dispose();
        _instance.Dispose();

        _disposed = true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Vertex(float3 position, float3 color)
    {
        public float3 Position = position;
        public float3 Color = color;
    }
}
