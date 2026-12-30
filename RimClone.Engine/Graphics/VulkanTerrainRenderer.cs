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
using RimClone.Engine.UI;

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

    private VkSwapchainKHR _swapchain;
    private VkPresentModeKHR _presentMode;
    private readonly VkFormat _colorFormat;
    private readonly VkColorSpaceKHR _colorSpace;
    private readonly VkExtent2D _extent;
    private VkImage[] _swapchainImages = [];
    private VkImageView[] _imageViews = [];
    private readonly VkPresentModeKHR[] _supportedPresentModes;
    private readonly string _supportedPresentModesText;
    private readonly VkRenderPass _renderPass;
    private readonly FrameContext[] _frames;
    private VkSemaphore[] _renderFinished = [];
    private readonly int _timestampValidBits;
    private readonly float _timestampPeriodNanoseconds;
    private readonly bool _gpuTimestampSupported;

    internal const int TerrainMaxRaySteps = 320;
    internal const bool TerrainAirPageDdaEnabled = true;
    internal const float TerrainFarMinStepMaxMeters = 4.0f;
    internal const float TerrainFarShadingDistanceMeters = 300f;

    private const int FramesInFlight = 2;
    private CommandBuffer _commandBuffer;
    private int _frameIndex;
    private long _nextFrameSerial;
    private long _recordingFrameSerial;


    private readonly VkCommandPool _commandPool;

    private long _frameFenceWaitTicks;
    private long _frameFenceWaitMaxTicks;
    private int _frameFenceWaitFrames;
    private int _lastReportedTerrainRenderMode = int.MinValue;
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
        public TerrainVolumeBenchMode SubmittedVolumeBenchMode { get; set; }
        public List<PendingSparsePageUpload> PendingSparseUploads { get; } = new(4);
        public List<PendingSparseMarkerUpload> PendingSparseMarkerUploads { get; } = new(2);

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
    public int RenderWidth => checked((int)_extent.Width);
    public int RenderHeight => checked((int)_extent.Height);
    public string PresentModeName => GetPresentModeLabel(_presentMode);
    public bool VSyncEnabled => _presentMode != VkPresentModeKHR.ImmediateKHR;

    public VulkanTerrainRenderer(GlfwWindow window, EnginePresentMode requestedPresentMode)
    {
        BootTrace.Step("Vulkan.GetInstanceProcAddr BEGIN");
        _ = Vulkan.GetInstanceProcAddr;
        BootTrace.Step("Vulkan.GetInstanceProcAddr DONE");

        var instanceExtensions = new HashSet<string>();
        VulkanHelpers.AddPlatformRequiredExtensions(instanceExtensions);

        BootTrace.Step("GLFW.GetRequiredInstanceExtensions BEGIN");
        var glfwExtensions = Glfw.GetRequiredInstanceExtensions(out var glfwExtensionCount);
        BootTrace.Step($"GLFW.GetRequiredInstanceExtensions DONE count={glfwExtensionCount}");
        for (var i = 0; i < glfwExtensionCount; i++)
            instanceExtensions.Add(Utf8.GetString(glfwExtensions[i]));

        BootTrace.Step($"Vulkan.CreateInstance BEGIN extensions={instanceExtensions.Count}");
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
        BootTrace.Step("Vulkan.CreateInstance DONE");

        BootTrace.Step("GLFW.CreateWindowSurface BEGIN");
        if (Glfw.CreateWindowSurface(_instance.VkHandle, window, out var surfaceHandle) != (int)VkResult.Success)
            throw new InvalidOperationException("GLFW failed to create the Vulkan surface.");

        _surface = new VkSurfaceKHR((nint)surfaceHandle);
        BootTrace.Step("GLFW.CreateWindowSurface DONE");

        PhysicalDevice? selectedDevice = null;
        int selectedQueueFamily = -1;
        int selectedQueueTimestampValidBits = 0;
        int selectedDeviceScore = int.MinValue;
        VkPhysicalDeviceProperties selectedProperties = default;

        BootTrace.Step("Vulkan.EnumeratePhysicalDevices BEGIN");
        foreach (PhysicalDevice candidate in _instance.PhysicalDevices)
        {
            VkQueueFamilyProperties[] families =
                new VkQueueFamilyProperties[candidate.GetQueueFamilyProperties_Count()];
            candidate.GetQueueFamilyProperties_Write(families);

            int candidateQueueFamily = -1;
            int candidateTimestampValidBits = 0;
            for (int i = 0; i < families.Length; i++)
            {
                bool supportsGraphics =
                    (families[i].QueueFlags & VkQueueFlags.GraphicsBit) != 0;

                if (supportsGraphics && candidate.GetSurfaceSupportKHR(i, _surface))
                {
                    candidateQueueFamily = i;
                    candidateTimestampValidBits = families[i].TimestampValidBits;
                    break;
                }
            }

            if (candidateQueueFamily < 0)
                continue;

            VkPhysicalDeviceProperties properties = candidate.GetProperties();
            int score = properties.DeviceType switch
            {
                VkPhysicalDeviceType.DiscreteGpu => 10_000,
                VkPhysicalDeviceType.IntegratedGpu => 5_000,
                VkPhysicalDeviceType.VirtualGpu => 3_000,
                VkPhysicalDeviceType.Other => 2_000,
                VkPhysicalDeviceType.Cpu => 1_000,
                _ => 0
            };

            if (score <= selectedDeviceScore)
                continue;

            selectedDevice = candidate;
            selectedQueueFamily = candidateQueueFamily;
            selectedQueueTimestampValidBits = candidateTimestampValidBits;
            selectedDeviceScore = score;
            selectedProperties = properties;
        }

        _physicalDevice = selectedDevice
            ?? throw new InvalidOperationException(
                "No Vulkan GPU supports both graphics and presentation.");
        BootTrace.Step($"Vulkan.EnumeratePhysicalDevices DONE selectedQueueFamily={selectedQueueFamily}");

        int presentModeCount = _physicalDevice.GetSurfacePresentModesKHR_Count(_surface);
        _supportedPresentModes = new VkPresentModeKHR[presentModeCount];
        _physicalDevice.GetSurfacePresentModesKHR_Write(_surface, _supportedPresentModes);
        if (_supportedPresentModes.Length == 0)
            throw new InvalidOperationException("The Vulkan surface exposes no presentation modes.");

        _supportedPresentModesText = string.Join(
            ",",
            _supportedPresentModes.Select(static mode => GetPresentModeLabel(mode)));
        if (Array.IndexOf(_supportedPresentModes, VkPresentModeKHR.FifoKHR) < 0)
            throw new InvalidOperationException(
                $"The Vulkan surface does not expose mandatory FIFO present mode. Supported: [{_supportedPresentModesText}]");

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
            $"score={selectedDeviceScore} " +
            $"timestamps={_gpuTimestampSupported} timestampValidBits={_timestampValidBits} " +
            $"timestampPeriodNs={_timestampPeriodNanoseconds:0.###}";
        Console.WriteLine(selectedDeviceInfo);
        BootTrace.Step(selectedDeviceInfo);
        TerrainDiagnostics.Checkpoint(selectedDeviceInfo);

        var deviceExtensions = new HashSet<string>();
        VulkanHelpers.AddSwapchainExtensions(deviceExtensions);
        VulkanHelpers.AddMandatoryIfSupportedDeviceExtensions(deviceExtensions, _physicalDevice);

        VkPhysicalDeviceFeatures enabledFeatures = default;
        float queuePriority = 1.0f;
        BootTrace.Step($"Vulkan.CreateDevice BEGIN queueFamily={selectedQueueFamily}");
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
        BootTrace.Step("Vulkan.CreateDevice DONE");

        BootTrace.Step("Vulkan.GetGraphicsQueue BEGIN");
        _graphicsQueue = _device.GetQueue(selectedQueueFamily, 0);
        BootTrace.Step("Vulkan.GetGraphicsQueue DONE");

        BootTrace.Step("Vulkan.CreateVmaAllocator BEGIN");
        _allocator = _device.CreateVmaAllocator(
            new VmaAllocatorCreateInfo
            {
                Instance = _instance,
                PhysicalDevice = _physicalDevice,
                Device = _device,
                VulkanApiVersion = (uint)VulkanHelpers.Api.VERSION_1_3
            });
        BootTrace.Step("Vulkan.CreateVmaAllocator DONE");

        BootTrace.Step("Vulkan.GetSurfaceCapabilities BEGIN");
        VkSurfaceCapabilitiesKHR capabilities =
            _physicalDevice.GetSurfaceCapabilitiesKHR(_surface);
        BootTrace.Step($"Vulkan.GetSurfaceCapabilities DONE minImages={capabilities.MinImageCount} maxImages={capabilities.MaxImageCount}");

        int imageCount = Math.Max(capabilities.MinImageCount, 3);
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

        BootTrace.Step("Vulkan.GetSurfaceFormats BEGIN");
        Span<VkSurfaceFormatKHR> surfaceFormats =
            stackalloc VkSurfaceFormatKHR[_physicalDevice.GetSurfaceFormatsKHR_Count(_surface)];
        _physicalDevice.GetSurfaceFormatsKHR_Write(_surface, surfaceFormats);
        if (surfaceFormats.IsEmpty)
            throw new InvalidOperationException("The Vulkan surface exposes no image formats.");

        BootTrace.Step($"Vulkan.GetSurfaceFormats DONE count={surfaceFormats.Length}");
        VkSurfaceFormatKHR surfaceFormat = surfaceFormats[0];
        _colorFormat = surfaceFormat.Format;
        _colorSpace = surfaceFormat.ColorSpace;

        _presentMode = ResolvePresentMode(requestedPresentMode);
        BootTrace.Step($"Vulkan.CreateSwapchain BEGIN presentMode={_presentMode} extent={_extent.Width}x{_extent.Height}");
        _swapchain = CreateSwapchain(
            _presentMode,
            default,
            out _swapchainImages,
            out _imageViews);
        BootTrace.Step($"Vulkan.CreateSwapchain DONE images={_swapchainImages.Length} views={_imageViews.Length}");

        BootTrace.Step("Vulkan.CreateRenderPass BEGIN");
        _renderPass = CreateRenderPass();
        BootTrace.Step("Vulkan.CreateRenderPass DONE");

        BootTrace.Step("Vulkan.CreateCommandPool BEGIN");
        _commandPool = _device.CreateCommandPool(
            new VkCommandPoolCreateInfo
            {
                QueueFamilyIndex = selectedQueueFamily,
                Flags = VkCommandPoolCreateFlags.ResetCommandBufferBit
            },
            null);
        BootTrace.Step("Vulkan.CreateCommandPool DONE");

        var commandBuffers = new CommandBuffer[FramesInFlight];
        BootTrace.Step($"Vulkan.AllocateCommandBuffers BEGIN count={FramesInFlight}");
        _device.AllocateCommandBuffers(
            new VkCommandBufferAllocateInfo
            {
                CommandPool = _commandPool,
                Level = VkCommandBufferLevel.Primary
            },
            commandBuffers);
        BootTrace.Step("Vulkan.AllocateCommandBuffers DONE");

        _frames = new FrameContext[FramesInFlight];
        for (int i = 0; i < FramesInFlight; i++)
        {
            BootTrace.Step($"Vulkan.Frame[{i}].CreateDepthResources BEGIN");
            (VkImage depthImage, VmaAllocation depthAllocation, VkImageView depthView) =
                CreateDepthResources();
            BootTrace.Step($"Vulkan.Frame[{i}].CreateDepthResources DONE");

            BootTrace.Step($"Vulkan.Frame[{i}].CreateFence BEGIN");
            VkFence fence = _device.CreateFence(VkFenceCreateFlags.SignaledBit, null);
            BootTrace.Step($"Vulkan.Frame[{i}].CreateFence DONE");

            BootTrace.Step($"Vulkan.Frame[{i}].CreateImageAvailableSemaphore BEGIN");
            VkSemaphore imageAvailable = _device.CreateSemaphore(new VkSemaphoreCreateInfo(), null);
            BootTrace.Step($"Vulkan.Frame[{i}].CreateImageAvailableSemaphore DONE");

            var frame = new FrameContext(
                commandBuffers[i],
                fence,
                imageAvailable,
                depthImage,
                depthAllocation,
                depthView);
            BootTrace.Step($"Vulkan.Frame[{i}].CreateFramebuffers BEGIN");
            frame.Framebuffers = CreateFramebuffers(depthView, _imageViews);
            BootTrace.Step($"Vulkan.Frame[{i}].CreateFramebuffers DONE count={frame.Framebuffers.Length}");
            _frames[i] = frame;
        }

        _renderFinished = new VkSemaphore[_swapchainImages.Length];
        for (int i = 0; i < _renderFinished.Length; i++)
        {
            BootTrace.Step($"Vulkan.RenderFinishedSemaphore[{i}] BEGIN");
            _renderFinished[i] = _device.CreateSemaphore(new VkSemaphoreCreateInfo(), null);
            BootTrace.Step($"Vulkan.RenderFinishedSemaphore[{i}] DONE");
        }

        BootTrace.Step("Vulkan.InitializeGpuTimestampQueries BEGIN");
        InitializeGpuTimestampQueries();
        BootTrace.Step("Vulkan.InitializeGpuTimestampQueries DONE");

        BootTrace.Step("Vulkan.EntityInstancedPass.Initialize BEGIN");
        EnsureEntityInstancedResources();
        BootTrace.Step($"Vulkan.EntityInstancedPass.Initialize DONE ready={_entityResourcesReady}");
    }

    private static string GetPresentModeLabel(VkPresentModeKHR mode) =>
        mode switch
        {
            VkPresentModeKHR.FifoKHR => "FIFO",
            VkPresentModeKHR.MailboxKHR => "Mailbox",
            VkPresentModeKHR.ImmediateKHR => "Immediate",
            _ => mode.ToString()
        };

    private bool SupportsPresentMode(VkPresentModeKHR mode) =>
        Array.IndexOf(_supportedPresentModes, mode) >= 0 &&
        (mode != VkPresentModeKHR.MailboxKHR || MinImageCount >= 3);

    private VkPresentModeKHR ResolvePresentMode(EnginePresentMode requested)
    {
        VkPresentModeKHR selected;
        VkPresentModeKHR rejected = default;
        bool unsupported = false;

        if (requested == EnginePresentMode.AutoLowLatency)
        {
            if (SupportsPresentMode(VkPresentModeKHR.MailboxKHR))
            {
                selected = VkPresentModeKHR.MailboxKHR;
            }
            else if (SupportsPresentMode(VkPresentModeKHR.ImmediateKHR))
            {
                selected = VkPresentModeKHR.ImmediateKHR;
                rejected = VkPresentModeKHR.MailboxKHR;
                unsupported = true;
            }
            else
            {
                selected = VkPresentModeKHR.FifoKHR;
                rejected = VkPresentModeKHR.MailboxKHR;
                unsupported = true;
            }
        }
        else
        {
            VkPresentModeKHR desired = requested switch
            {
                EnginePresentMode.Mailbox => VkPresentModeKHR.MailboxKHR,
                EnginePresentMode.Fifo => VkPresentModeKHR.FifoKHR,
                EnginePresentMode.Immediate => VkPresentModeKHR.ImmediateKHR,
                _ => VkPresentModeKHR.MailboxKHR
            };

            if (SupportsPresentMode(desired))
            {
                selected = desired;
            }
            else
            {
                selected = VkPresentModeKHR.FifoKHR;
                rejected = desired;
                unsupported = true;
            }
        }

        if (unsupported)
        {
            TerrainDiagnostics.Gpu(
                $"PRESENT_MODE_UNSUPPORTED requested={requested} " +
                $"rejected={GetPresentModeLabel(rejected)} " +
                $"selected={GetPresentModeLabel(selected)} " +
                $"supportedModes=[{_supportedPresentModesText}] " +
                $"mailboxImageCountAllowed={MinImageCount >= 3}");
        }

        TerrainDiagnostics.Gpu(
            $"PRESENT_MODE_SELECTED requested={requested} " +
            $"selected={GetPresentModeLabel(selected)} " +
            $"supportedModes=[{_supportedPresentModesText}] " +
            $"swapchainMinImageCount={MinImageCount}");
        return selected;
    }

    public bool ApplyPresentMode(EnginePresentMode requested)
    {
        VkPresentModeKHR desired = ResolvePresentMode(requested);
        if (desired == _presentMode)
            return false;

        RecreateSwapchain(desired);
        return true;
    }

    private VkSwapchainKHR CreateSwapchain(
        VkPresentModeKHR presentMode,
        VkSwapchainKHR oldSwapchain,
        out VkImage[] images,
        out VkImageView[] imageViews)
    {
        VkSurfaceCapabilitiesKHR capabilities =
            _physicalDevice.GetSurfaceCapabilitiesKHR(_surface);

        int imageCount = Math.Max(MinImageCount, capabilities.MinImageCount);
        if (capabilities.MaxImageCount > 0)
            imageCount = Math.Min(imageCount, capabilities.MaxImageCount);
        if (presentMode == VkPresentModeKHR.MailboxKHR && imageCount < 3)
            throw new InvalidOperationException("Mailbox requires at least three swapchain images.");

        VkCompositeAlphaFlagsKHR[] alphaModes =
        [
            VkCompositeAlphaFlagsKHR.OpaqueBitKHR,
            VkCompositeAlphaFlagsKHR.PreMultipliedBitKHR,
            VkCompositeAlphaFlagsKHR.PostMultipliedBitKHR,
            VkCompositeAlphaFlagsKHR.InheritBitKHR
        ];
        VkCompositeAlphaFlagsKHR compositeAlpha =
            alphaModes.First(mode => (capabilities.SupportedCompositeAlpha & mode) != 0);

        VkSwapchainKHR swapchain = _device.CreateSwapchainKHR(
            new VkSwapchainCreateInfoKHR
            {
                Surface = _surface,
                MinImageCount = imageCount,
                ImageFormat = _colorFormat,
                ImageColorSpace = _colorSpace,
                ImageExtent = _extent,
                ImageArrayLayers = 1,
                ImageUsage = VkImageUsageFlags.ColorAttachmentBit,
                ImageSharingMode = VkSharingMode.Exclusive,
                PreTransform = capabilities.CurrentTransform,
                CompositeAlpha = compositeAlpha,
                PresentMode = presentMode,
                Clipped = true,
                OldSwapchain = oldSwapchain
            },
            null);

        images = new VkImage[_device.GetSwapchainImagesKHR_Count(swapchain)];
        _device.GetSwapchainImagesKHR_Write(swapchain, images);

        VkImageSubresourceRange colorRange = new()
        {
            AspectMask = VkImageAspectFlags.ColorBit,
            LevelCount = 1,
            LayerCount = 1
        };

        imageViews = new VkImageView[images.Length];
        for (int i = 0; i < images.Length; i++)
        {
            imageViews[i] = _device.CreateImageView(
                new VkImageViewCreateInfo
                {
                    Image = images[i],
                    ViewType = VkImageViewType._2D,
                    Format = _colorFormat,
                    SubresourceRange = colorRange
                },
                null);
        }

        return swapchain;
    }

    private void RecreateSwapchain(VkPresentModeKHR presentMode)
    {
        _device.WaitIdle();

        VkSwapchainKHR oldSwapchain = _swapchain;
        VkImageView[] oldImageViews = _imageViews;
        VkSemaphore[] oldRenderFinished = _renderFinished;
        VkFramebuffer[][] oldFramebuffers = new VkFramebuffer[_frames.Length][];
        for (int i = 0; i < _frames.Length; i++)
            oldFramebuffers[i] = _frames[i].Framebuffers;

        VkSwapchainKHR newSwapchain = CreateSwapchain(
            presentMode,
            oldSwapchain,
            out VkImage[] newImages,
            out VkImageView[] newImageViews);

        VkFramebuffer[][] newFramebuffers = new VkFramebuffer[_frames.Length][];
        VkSemaphore[] newRenderFinished = new VkSemaphore[newImages.Length];
        int createdSemaphoreCount = 0;
        try
        {
            for (int i = 0; i < _frames.Length; i++)
                newFramebuffers[i] = CreateFramebuffers(_frames[i].DepthView, newImageViews);
            for (int i = 0; i < newRenderFinished.Length; i++)
            {
                newRenderFinished[i] = _device.CreateSemaphore(new VkSemaphoreCreateInfo(), null);
                createdSemaphoreCount++;
            }
        }
        catch
        {
            foreach (VkFramebuffer[]? framebuffers in newFramebuffers)
                if (framebuffers is not null)
                    foreach (VkFramebuffer framebuffer in framebuffers)
                        _device.DestroyFramebuffer(framebuffer, null);
            for (int i = 0; i < createdSemaphoreCount; i++)
                _device.DestroySemaphore(newRenderFinished[i], null);
            foreach (VkImageView imageView in newImageViews)
                _device.DestroyImageView(imageView, null);
            _device.DestroySwapchainKHR(newSwapchain, null);
            throw;
        }

        foreach (VkFramebuffer[] framebuffers in oldFramebuffers)
            foreach (VkFramebuffer framebuffer in framebuffers)
                _device.DestroyFramebuffer(framebuffer, null);
        foreach (VkSemaphore semaphore in oldRenderFinished)
            _device.DestroySemaphore(semaphore, null);
        foreach (VkImageView imageView in oldImageViews)
            _device.DestroyImageView(imageView, null);
        _device.DestroySwapchainKHR(oldSwapchain, null);

        _swapchain = newSwapchain;
        _swapchainImages = newImages;
        _imageViews = newImageViews;
        _renderFinished = newRenderFinished;
        _presentMode = presentMode;
        for (int i = 0; i < _frames.Length; i++)
            _frames[i].Framebuffers = newFramebuffers[i];

        TerrainDiagnostics.Gpu(
            $"SWAPCHAIN_RECREATED presentMode={PresentModeName} imageCount={ImageCount} " +
            $"extent={RenderWidth}x{RenderHeight}");
    }

}
