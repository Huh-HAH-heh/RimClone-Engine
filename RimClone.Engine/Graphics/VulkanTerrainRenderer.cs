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

using RimClone.Engine.Diagnostics;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.Graphics;

/// <summary>
/// Vulkan renderer for immutable terrain surface packets. Each render tile owns
/// one persistent VMA vertex buffer; camera changes only update push constants.
/// A changed tile is uploaded into a replacement buffer before its old buffer
/// is released.
/// </summary>
internal sealed unsafe partial class VulkanTerrainRenderer : IDisposable
{
    private readonly Instance _instance;
    private readonly PhysicalDevice _physicalDevice;
    private readonly VkSurfaceKHR _surface;
    private readonly DeviceEx _device;
    private readonly Queue _graphicsQueue;
    private readonly VmaAllocator _allocator;
    private readonly TerrainGpuDensityStorage? _terrainGpuDensity;

    private readonly VkSwapchainKHR _swapchain;
    private readonly VkPresentModeKHR _presentMode;
    private readonly VkFormat _colorFormat;
    private readonly VkExtent2D _extent;
    private readonly VkImage[] _swapchainImages;
    private readonly VkImageView[] _imageViews;
    private readonly VkRenderPass _renderPass;
    private readonly FrameContext[] _frames;
    private readonly VkSemaphore[] _renderFinished;
    private readonly int _timestampValidBits;
    private readonly float _timestampPeriodNanoseconds;
    private readonly bool _gpuTimestampSupported;

    private const int FramesInFlight = 2;
    private CommandBuffer _commandBuffer;
    private int _frameIndex;
    private long _nextFrameSerial;
    private long _recordingFrameSerial;

    private readonly VkPipelineLayout _terrainPipelineLayout;
    private readonly VkPipeline _skyPipeline;
    private readonly VkPipeline _terrainPipeline;
    private readonly VkPipeline _terrainWireHiddenPipeline;
    private readonly VkPipeline _terrainWireVisiblePipeline;

    private readonly VkCommandPool _commandPool;

    private readonly Dictionary<TerrainChunkCoord, GpuChunk> _terrainChunks = new();
    private readonly Queue<RetiredTerrainChunk> _retiredTerrainChunks = new();
    private TerrainChunkCoord[]? _activeTerrainChunks;
    private bool _terrainFrustumCulling = true;
    private long _gpuVertexCount;
    private long _gpuTriangleCount;
    private long _gpuVertexBytes;
    private long _gpuIndexBytes;
    private long _gpuCpuIndexBytes;
    private long _frameFenceWaitTicks;
    private long _frameFenceWaitMaxTicks;
    private int _frameFenceWaitFrames;
    private bool _disposed;

    private sealed class FrameContext
    {
        public CommandBuffer CommandBuffer { get; }
        public VkFence Fence { get; }
        public VkSemaphore ImageAvailable { get; }
        public VkImage DepthImage { get; }
        public VmaAllocation DepthAllocation { get; }
        public VkImageView DepthView { get; }
        public VkFramebuffer[] Framebuffers { get; set; } = [];
        public VkQueryPool TimestampPool { get; set; }
        public long SubmittedSerial { get; set; }
        public long CompletedSerial { get; set; }

        public FrameContext(
            CommandBuffer commandBuffer,
            VkFence fence,
            VkSemaphore imageAvailable,
            VkImage depthImage,
            VmaAllocation depthAllocation,
            VkImageView depthView)
        {
            CommandBuffer = commandBuffer;
            Fence = fence;
            ImageAvailable = imageAvailable;
            DepthImage = depthImage;
            DepthAllocation = depthAllocation;
            DepthView = depthView;
        }
    }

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
        _gpuIndexBytes,
        _gpuCpuIndexBytes);

    public void SetTerrainDrawList(
        TerrainChunkCoord[]? activeChunks,
        bool enableFrustumCulling)
    {
        bool drawListChanged = !ReferenceEquals(_activeTerrainChunks, activeChunks);
        _activeTerrainChunks = activeChunks;
        _terrainFrustumCulling = enableFrustumCulling;
        if (drawListChanged)
        {
            // New active nodes may have arrived after the last brush-preview
            // snapshot. In-flight batches from the old coverage are rejected.
            _fastLodDrawListGeneration++;
            _fastLodPreparedRevision = -1;
        }

        // Also picks up same-key mesh replacements uploaded earlier this frame.
        StartFastLodPreviewPreparation();
    }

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
        int selectedQueueTimestampValidBits = 0;
        int selectedDeviceScore = int.MinValue;
        VkPhysicalDeviceProperties selectedProperties = default;
        bool selectedMeshShaderFeature = false;
        bool selectedIndirectCountExtension = false;
        bool selectedMultiDrawIndirect = false;
        var deviceRejections = new List<string>();

        foreach (PhysicalDevice candidate in _instance.PhysicalDevices)
        {
            VkPhysicalDeviceProperties properties = candidate.GetProperties();
            VkQueueFamilyProperties[] families =
                new VkQueueFamilyProperties[candidate.GetQueueFamilyProperties_Count()];
            candidate.GetQueueFamilyProperties_Write(families);

            int candidateQueueFamily = -1;
            int candidateTimestampValidBits = 0;
            for (int i = 0; i < families.Length; i++)
            {
                bool supportsGraphics =
                    (families[i].QueueFlags & VkQueueFlags.GraphicsBit) != 0;
                bool supportsCompute =
                    (families[i].QueueFlags & VkQueueFlags.ComputeBit) != 0;

                if (supportsGraphics &&
                    supportsCompute &&
                    candidate.GetSurfaceSupportKHR(i, _surface))
                {
                    candidateQueueFamily = i;
                    candidateTimestampValidBits = families[i].TimestampValidBits;
                    break;
                }
            }

            if (candidateQueueFamily < 0)
            {
                deviceRejections.Add(
                    $"type={properties.DeviceType} vendor=0x{properties.VendorID:X4} " +
                    $"device=0x{properties.DeviceID:X4} reason=no_graphics_compute_present_queue");
                continue;
            }
            bool hasMeshShaderExtension = candidate.SupportsExtension("VK_EXT_mesh_shader"u8);
            VkPhysicalDeviceMeshShaderFeaturesEXT meshFeatures = new();
            VkPhysicalDeviceFeatures2 featureQuery = new()
            {
                Next = hasMeshShaderExtension ? &meshFeatures : null
            };
            candidate.GetFeatures2(ref featureQuery);

            bool supportsMultiDrawIndirect = featureQuery.Features.MultiDrawIndirect;
            int maxDrawIndirectCount = properties.Limits.MaxDrawIndirectCount;
            if (maxDrawIndirectCount == 0)
            {
                deviceRejections.Add(
                    $"type={properties.DeviceType} vendor=0x{properties.VendorID:X4} " +
                    $"device=0x{properties.DeviceID:X4} reason=maxDrawIndirectCount_zero");
                continue;
            }

            bool supportsMeshShaderFeature =
                hasMeshShaderExtension && meshFeatures.MeshShader;
            bool supportsIndirectCount =
                candidate.SupportsExtension("VK_KHR_draw_indirect_count"u8);

            int score = properties.DeviceType switch
            {
                VkPhysicalDeviceType.DiscreteGpu => 10_000,
                VkPhysicalDeviceType.IntegratedGpu => 5_000,
                VkPhysicalDeviceType.VirtualGpu => 3_000,
                VkPhysicalDeviceType.Other => 2_000,
                VkPhysicalDeviceType.Cpu => 1_000,
                _ => 0
            };

            // Prefer hardware that can run the future GPU-driven path, but keep
            // both extensions optional until their pipelines are actually enabled.
            if (supportsMeshShaderFeature)
                score += 500;
            if (supportsIndirectCount)
                score += 100;

            if (score <= selectedDeviceScore)
                continue;

            selectedDevice = candidate;
            selectedQueueFamily = candidateQueueFamily;
            selectedQueueTimestampValidBits = candidateTimestampValidBits;
            selectedDeviceScore = score;
            selectedProperties = properties;
            selectedMeshShaderFeature = supportsMeshShaderFeature;
            selectedIndirectCountExtension = supportsIndirectCount;
            selectedMultiDrawIndirect = supportsMultiDrawIndirect;
        }

        if (selectedDevice is null)
        {
            string rejectionDetails = deviceRejections.Count == 0
                ? "No Vulkan physical devices were enumerated."
                : string.Join(" | ", deviceRejections);
            throw new NotSupportedException(
                "GPU terrain requires one queue family supporting graphics+compute+present and " +
                "maxDrawIndirectCount >= 1. multiDrawIndirect is optional; fixed indirect-page " +
                $"submission is used when unavailable. Device details: {rejectionDetails}. " +
                "CPU chunk traversal fallback is disabled.");
        }

        _physicalDevice = selectedDevice;

        _timestampValidBits = selectedQueueTimestampValidBits;
        _timestampPeriodNanoseconds = selectedProperties.Limits.TimestampPeriod;
        _gpuTimestampSupported =
            selectedQueueTimestampValidBits > 0 &&
            selectedProperties.Limits.TimestampComputeAndGraphics &&
            float.IsFinite(_timestampPeriodNanoseconds) &&
            _timestampPeriodNanoseconds > 0f;

        string selectedDeviceInfo =
            $"GPU_DEVICE_SELECTED type={selectedProperties.DeviceType} " +
            $"vendor=0x{selectedProperties.VendorID:X4} device=0x{selectedProperties.DeviceID:X4} " +
            $"score={selectedDeviceScore} meshShaderFeature={selectedMeshShaderFeature} " +
            $"drawIndirectCountExtension={selectedIndirectCountExtension} " +
            $"multiDrawIndirect={selectedMultiDrawIndirect} " +
            $"maxDrawIndirectCount={selectedProperties.Limits.MaxDrawIndirectCount} " +
            $"timestamps={_gpuTimestampSupported} timestampValidBits={_timestampValidBits} " +
            $"timestampPeriodNs={_timestampPeriodNanoseconds:0.###}";
        Console.WriteLine(selectedDeviceInfo);
        TerrainDiagnostics.Checkpoint(selectedDeviceInfo);

        var deviceExtensions = new HashSet<string>();
        VulkanHelpers.AddSwapchainExtensions(deviceExtensions);
        VulkanHelpers.AddMandatoryIfSupportedDeviceExtensions(deviceExtensions, _physicalDevice);

        VkPhysicalDeviceFeatures enabledFeatures = default;
        enabledFeatures.MultiDrawIndirect = selectedMultiDrawIndirect;
        float queuePriority = 1.0f;
        _device = _physicalDevice.CreateDevice(
            new DeviceEx.CreateInfo
            {
                Extensions = deviceExtensions,
                Features = &enabledFeatures,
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

        int presentModeCount = _physicalDevice.GetSurfacePresentModesKHR_Count(_surface);
        Span<VkPresentModeKHR> availablePresentModes =
            stackalloc VkPresentModeKHR[presentModeCount];
        _physicalDevice.GetSurfacePresentModesKHR_Write(_surface, availablePresentModes);

        bool supportsMailbox = false;
        foreach (VkPresentModeKHR mode in availablePresentModes)
        {
            if (mode == VkPresentModeKHR.MailboxKHR)
            {
                supportsMailbox = true;
                break;
            }
        }

        bool mailboxCanUseThreeImages =
            capabilities.MaxImageCount == 0 || capabilities.MaxImageCount >= 3;
        _presentMode = supportsMailbox && mailboxCanUseThreeImages
            ? VkPresentModeKHR.MailboxKHR
            : VkPresentModeKHR.FifoKHR;

        int desiredImageCount = _presentMode == VkPresentModeKHR.MailboxKHR ? 3 : 2;
        int imageCount = Math.Max(capabilities.MinImageCount, desiredImageCount);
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
                PresentMode = _presentMode,
                Clipped = true
            },
            null);

        _swapchainImages = new VkImage[_device.GetSwapchainImagesKHR_Count(_swapchain)];
        _device.GetSwapchainImagesKHR_Write(_swapchain, _swapchainImages);
        TerrainDiagnostics.Gpu(
            $"SWAPCHAIN_READY presentMode={_presentMode} images={_swapchainImages.Length} " +
            $"requestedImages={imageCount} mailboxSupported={supportsMailbox} " +
            $"maxImageCount={capabilities.MaxImageCount}");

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

        _renderPass = CreateRenderPass();

        _terrainPipelineLayout = CreateTerrainPipelineLayout();
        _skyPipeline = CreateSkyPipeline();
        _terrainPipeline = CreateTerrainPipeline();
        _terrainWireHiddenPipeline = CreateTerrainWirePipeline(depthTest: false);
        _terrainWireVisiblePipeline = CreateTerrainWirePipeline(depthTest: true);

        _commandPool = _device.CreateCommandPool(
            new VkCommandPoolCreateInfo
            {
                QueueFamilyIndex = selectedQueueFamily,
                Flags = VkCommandPoolCreateFlags.ResetCommandBufferBit
            },
            null);

        var commandBuffers = new CommandBuffer[FramesInFlight];
        _device.AllocateCommandBuffers(
            new VkCommandBufferAllocateInfo
            {
                CommandPool = _commandPool,
                Level = VkCommandBufferLevel.Primary
            },
            commandBuffers);

        _frames = new FrameContext[FramesInFlight];
        for (int i = 0; i < FramesInFlight; i++)
        {
            (VkImage depthImage, VmaAllocation depthAllocation, VkImageView depthView) =
                CreateDepthResources();

            var frame = new FrameContext(
                commandBuffers[i],
                _device.CreateFence(VkFenceCreateFlags.SignaledBit, null),
                _device.CreateSemaphore(new VkSemaphoreCreateInfo(), null),
                depthImage,
                depthAllocation,
                depthView);
            frame.Framebuffers = CreateFramebuffers(depthView);
            _frames[i] = frame;
        }

        _renderFinished = new VkSemaphore[_swapchainImages.Length];
        for (int i = 0; i < _renderFinished.Length; i++)
            _renderFinished[i] = _device.CreateSemaphore(new VkSemaphoreCreateInfo(), null);

        InitializeGpuTimestampQueries();

        // The entire world-rendering path is offline while the renderer is rewritten.
        // Do not allocate density images, readback buffers, Surface-Nets pages or compute pipelines.
        _terrainGpuDensity = null;
        TerrainDiagnostics.Gpu(
            "WORLD_RENDERING_DISABLED mode=clear+imgui " +
            "terrainCompute=false surfaceNets=false sceneDraw=false");
    }

}
