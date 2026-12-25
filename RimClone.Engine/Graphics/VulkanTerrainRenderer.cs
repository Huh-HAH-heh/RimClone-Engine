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
    private readonly TerrainGpuBufferArena _terrainGpuBufferArena;

    private readonly VkSwapchainKHR _swapchain;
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
    private TerrainGpuSdfClassifier? _terrainGpuSdfClassifier;
    private TerrainGpuBatchMesher? _terrainGpuBatchMesher;
    private TerrainGpuLodSelector? _terrainGpuLodSelector;
    private TerrainGpuDrawCuller? _terrainGpuDrawCuller;
    private readonly bool _pageMaskViaFirstInstance;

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
    private readonly VkPipeline _terrainGpuWireHiddenPipeline;
    private readonly VkPipeline _terrainGpuWireVisiblePipeline;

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

    public bool GpuLodSelectionAvailable => _terrainGpuLodSelector is not null;

    public void SetTerrainGpuLodHierarchy(TerrainGpuLodHierarchyData hierarchy) =>
        _terrainGpuLodSelector?.SetHierarchy(hierarchy);

    public bool TryDequeueGpuLodSelection(out TerrainGpuLodSelectionResult result)
    {
        if (_terrainGpuLodSelector is not null)
            return _terrainGpuLodSelector.TryDequeue(out result);
        result = default;
        return false;
    }

    private TerrainChunkCoord[]? _heldTerrainDrawList;

    public void SetTerrainDrawList(
        TerrainChunkCoord[]? activeChunks,
        bool enableFrustumCulling)
    {
        bool drawListChanged = !ReferenceEquals(_activeTerrainChunks, activeChunks);
        _terrainFrustumCulling = enableFrustumCulling;

        // GPU-procedural nodes enter a shared batch before the GPU has
        // completed SDF, topology scan, output allocation and geometry emission.
        // Keep the previous active cover until every requested replacement is
        // actually drawable; otherwise coarse parents disappear and expose holes.
        TerrainChunkCoord waitingFor = default;
        string? waitingReason = null;
        if (activeChunks is not null)
        {
            foreach (TerrainChunkCoord coordinate in activeChunks)
            {
                if (!_terrainChunks.TryGetValue(coordinate, out GpuChunk? chunk))
                {
                    waitingFor = coordinate;
                    waitingReason = "missing-packet";
                    break;
                }

                if (chunk.GpuBatchNode is TerrainGpuBatchNode gpuMesh &&
                    !gpuMesh.IsReady &&
                    !gpuMesh.IsEmpty)
                {
                    waitingFor = coordinate;
                    waitingReason = gpuMesh.IsReleased ? "gpu-build-failed" : "gpu-pending";
                    break;
                }
            }
        }

        if (waitingReason is not null)
        {
            if (!ReferenceEquals(_heldTerrainDrawList, activeChunks))
            {
                _heldTerrainDrawList = activeChunks;
                TerrainDiagnostics.Gpu(
                    $"LOD_DRAW_LIST_HOLD waitingFor={waitingFor} reason={waitingReason} " +
                    $"requested={activeChunks!.Length} active={_activeTerrainChunks?.Length ?? _terrainChunks.Count} " +
                    $"pendingRemovals={_pendingTerrainRemovals.Count}");
            }
            return;
        }

        _heldTerrainDrawList = null;

        // Removals are staged until the requested cover is ready. A coordinate
        // still present in the new draw list may have been replaced in-place.
        if (_pendingTerrainRemovals.Count > 0)
        {
            _requestedTerrainKeys.Clear();
            if (activeChunks is not null)
            {
                foreach (TerrainChunkCoord coordinate in activeChunks)
                    _requestedTerrainKeys.Add(coordinate);
            }

            foreach (TerrainChunkCoord coordinate in _pendingTerrainRemovals)
            {
                if (!_requestedTerrainKeys.Contains(coordinate))
                    RemoveTerrainChunkImmediate(coordinate);
            }
            _pendingTerrainRemovals.Clear();
        }

        _activeTerrainChunks = activeChunks;
        if (drawListChanged)
        {
            // Rebuild only when the logical draw list changes. Upload/remove operations
            // maintain this resident-only index incrementally between rebuilds.
            RebuildActiveGpuChunks();

            // New active nodes may have arrived after the last brush-preview
            // snapshot. In-flight batches from the old coverage are rejected.
            _fastLodDrawListGeneration++;
            _fastLodPreparedRevision = -1;
        }

        // Rebuild only when active coverage or one of its resident meshes changed.
        RebuildGpuDrawGroups();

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
        bool selectedQueueSupportsCompute = false;
        int selectedDeviceScore = int.MinValue;
        VkPhysicalDeviceProperties selectedProperties = default;
        bool selectedMeshShaderFeature = false;
        bool selectedIndirectCountExtension = false;
        bool selectedMultiDrawIndirect = false;
        bool selectedDrawIndirectFirstInstance = false;
        int selectedMaxDrawIndirectCount = 1;

        foreach (PhysicalDevice candidate in _instance.PhysicalDevices)
        {
            VkQueueFamilyProperties[] families =
                new VkQueueFamilyProperties[candidate.GetQueueFamilyProperties_Count()];
            candidate.GetQueueFamilyProperties_Write(families);

            int candidateQueueFamily = -1;
            int candidateTimestampValidBits = 0;
            bool candidateQueueSupportsCompute = false;
            for (int i = 0; i < families.Length; i++)
            {
                bool supportsGraphics =
                    (families[i].QueueFlags & VkQueueFlags.GraphicsBit) != 0;
                bool supportsCompute =
                    (families[i].QueueFlags & VkQueueFlags.ComputeBit) != 0;

                if (!supportsGraphics || !candidate.GetSurfaceSupportKHR(i, _surface))
                    continue;

                // Prefer a graphics/present queue that can also execute compute,
                // but keep the device eligible when the optional GPU terrain path
                // is unavailable on this queue family.
                if (candidateQueueFamily < 0 ||
                    (TerrainGpuSourceSampleBlock.CaptureEnabled &&
                     supportsCompute && !candidateQueueSupportsCompute))
                {
                    candidateQueueFamily = i;
                    candidateTimestampValidBits = checked((int)families[i].TimestampValidBits);
                    candidateQueueSupportsCompute = supportsCompute;
                }

                if (!TerrainGpuSourceSampleBlock.CaptureEnabled || supportsCompute)
                    break;
            }

            if (candidateQueueFamily < 0)
                continue;

            VkPhysicalDeviceProperties properties = candidate.GetProperties();
            bool supportsMeshShaderFeature = false;
            VkPhysicalDeviceMeshShaderFeaturesEXT meshFeatures = new();
            VkPhysicalDeviceFeatures2 featureQuery = new()
            {
                Next = candidate.SupportsExtension("VK_EXT_mesh_shader"u8)
                    ? &meshFeatures
                    : null
            };
            candidate.GetFeatures2(ref featureQuery);
            if (candidate.SupportsExtension("VK_EXT_mesh_shader"u8))
                supportsMeshShaderFeature = meshFeatures.MeshShader;

            bool supportsMultiDrawIndirect = featureQuery.Features.MultiDrawIndirect;
            bool supportsDrawIndirectFirstInstance =
                featureQuery.Features.DrawIndirectFirstInstance;
            int maxDrawIndirectCount = Math.Max(
                1, checked((int)properties.Limits.MaxDrawIndirectCount));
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

            // Prefer a compute-capable device whenever a GPU terrain stage was
            // requested, but keep a graphics-only device as a valid CPU fallback.
            if (TerrainGpuSourceSampleBlock.CaptureEnabled && candidateQueueSupportsCompute)
                score += 20_000;

            // Both extensions remain optional until their pipelines are enabled.
            if (supportsMeshShaderFeature)
                score += 500;
            if (supportsIndirectCount)
                score += 100;
            if (supportsMultiDrawIndirect && maxDrawIndirectCount > 1)
                score += 250;
            if (supportsDrawIndirectFirstInstance)
                score += 125;

            if (score <= selectedDeviceScore)
                continue;

            selectedDevice = candidate;
            selectedQueueFamily = candidateQueueFamily;
            selectedQueueTimestampValidBits = candidateTimestampValidBits;
            selectedQueueSupportsCompute = candidateQueueSupportsCompute;
            selectedDeviceScore = score;
            selectedProperties = properties;
            selectedMeshShaderFeature = supportsMeshShaderFeature;
            selectedIndirectCountExtension = supportsIndirectCount;
            selectedMultiDrawIndirect = supportsMultiDrawIndirect;
            selectedDrawIndirectFirstInstance = supportsDrawIndirectFirstInstance;
            selectedMaxDrawIndirectCount = maxDrawIndirectCount;
        }

        _physicalDevice = selectedDevice
            ?? throw new InvalidOperationException(
                "No Vulkan GPU supports both graphics and presentation.");
        _pageMaskViaFirstInstance = selectedDrawIndirectFirstInstance;

        if (TerrainGpuSourceSampleBlock.CaptureEnabled &&
            !selectedQueueSupportsCompute)
        {
            TerrainGpuSourceSampleBlock.DisableProceduralSdf();
            TerrainGpuSourceSampleBlock.DisableMesh();
            TerrainGpuSourceSampleBlock.DisableClassifier();
            TerrainDiagnostics.Gpu(
                "GPU_TERRAIN_DISABLED reason=no-graphics-compute-queue fallback=cpu-transvoxel");
        }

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
            $"multiDrawIndirect={selectedMultiDrawIndirect} drawIndirectFirstInstance={selectedDrawIndirectFirstInstance} " +
            $"maxDrawIndirectCount={selectedMaxDrawIndirectCount} " +
            $"computeQueue={selectedQueueSupportsCompute} " +
            $"timestamps={_gpuTimestampSupported} timestampValidBits={_timestampValidBits} " +
            $"timestampPeriodNs={_timestampPeriodNanoseconds:0.###}";
        Console.WriteLine(selectedDeviceInfo);
        TerrainDiagnostics.Checkpoint(selectedDeviceInfo);

        var deviceExtensions = new HashSet<string>();
        VulkanHelpers.AddSwapchainExtensions(deviceExtensions);
        VulkanHelpers.AddMandatoryIfSupportedDeviceExtensions(deviceExtensions, _physicalDevice);

        float queuePriority = 1.0f;
        VkPhysicalDeviceFeatures enabledFeatures = default;
        enabledFeatures.MultiDrawIndirect = selectedMultiDrawIndirect;
        enabledFeatures.DrawIndirectFirstInstance = selectedDrawIndirectFirstInstance;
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
        _terrainGpuBufferArena = new TerrainGpuBufferArena(_device, _graphicsQueue);
        if (selectedMultiDrawIndirect &&
            selectedQueueSupportsCompute &&
            selectedMaxDrawIndirectCount > 1)
        {
            try
            {
                _terrainGpuDrawCuller = new TerrainGpuDrawCuller(
                    _device, _terrainGpuBufferArena, selectedMaxDrawIndirectCount);
                TerrainDiagnostics.Gpu(
                    $"GPU_DRAW_CULLER enabled maxDrawIndirectCount={selectedMaxDrawIndirectCount}");
            }
            catch (Exception exception)
            {
                _terrainGpuDrawCuller?.Dispose();
                _terrainGpuDrawCuller = null;
                TerrainDiagnostics.Gpu(
                    $"GPU_DRAW_CULLER_DISABLED reason=initialization-failed " +
                    $"type={exception.GetType().Name} message={exception.Message}");
            }
        }
        else
        {
            string reason = !selectedMultiDrawIndirect
                ? "multi-draw-indirect-unsupported"
                : !selectedQueueSupportsCompute
                    ? "graphics-queue-compute-unsupported"
                    : "max-draw-indirect-count-one";
            TerrainDiagnostics.Gpu($"GPU_DRAW_CULLER_DISABLED reason={reason}");
        }

        _allocator = _device.CreateVmaAllocator(
            new VmaAllocatorCreateInfo
            {
                Instance = _instance,
                PhysicalDevice = _physicalDevice,
                Device = _device,
                VulkanApiVersion = (uint)VulkanHelpers.Api.VERSION_1_3
            });

        if (selectedQueueSupportsCompute)
        {
            try
            {
                _terrainGpuLodSelector = new TerrainGpuLodSelector(
                    _device,
                    _allocator,
                    _terrainGpuBufferArena);
                TerrainDiagnostics.Gpu(
                    "GPU_LOD_SELECTOR ready; camera refinement and 2:1 balance are compute-driven");
            }
            catch (Exception exception)
            {
                _terrainGpuLodSelector?.Dispose();
                _terrainGpuLodSelector = null;
                TerrainDiagnostics.Gpu(
                    $"GPU_LOD_SELECTOR_DISABLED reason=initialization-failed " +
                    $"type={exception.GetType().Name} message={exception.Message} " +
                    "fallback=cpu-lod-selector");
            }
        }
        else
        {
            TerrainDiagnostics.Gpu("GPU_LOD_SELECTOR_DISABLED reason=no-compute-queue fallback=cpu-lod-selector");
        }

        if (TerrainGpuSourceSampleBlock.MeshEnabled)
        {
            try
            {
                _terrainGpuBatchMesher = new TerrainGpuBatchMesher(
                    _device,
                    _allocator,
                    _terrainGpuBufferArena,
                    selectedProperties.Limits.MinStorageBufferOffsetAlignment);
                TerrainDiagnostics.Gpu(
                    TerrainGpuSourceSampleBlock.ProceduralSdfEnabled
                        ? "GPU_PROCEDURAL_SDF requested for unedited transition-free nodes; validating counts asynchronously"
                        : "GPU_PROCEDURAL_SDF disabled; regular GPU meshing consumes CPU-captured SDF samples");
            }
            catch (Exception exception)
            {
                // GPU compute is an optional fast path. If its pipeline or lookup
                // resources cannot initialize, rebuild all future packets through
                // the CPU Transvoxel path instead of aborting renderer startup.
                _terrainGpuBatchMesher = null;
                TerrainGpuSourceSampleBlock.DisableProceduralSdf();
                TerrainGpuSourceSampleBlock.DisableMesh();
                TerrainDiagnostics.Gpu(
                    $"GPU_REGULAR_TRANSVOXEL_DISABLED reason=initialization-failed " +
                    $"type={exception.GetType().Name} message={exception.Message} " +
                    "fallback=cpu-transvoxel");
            }
        }

        VkSurfaceCapabilitiesKHR capabilities =
            _physicalDevice.GetSurfaceCapabilitiesKHR(_surface);

        int minImageCount = checked((int)capabilities.MinImageCount);
        int maxImageCount = checked((int)capabilities.MaxImageCount);
        int imageCount = Math.Max(minImageCount, 2);
        if (maxImageCount > 0)
            imageCount = Math.Min(imageCount, maxImageCount);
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

        _renderPass = CreateRenderPass();

        _terrainPipelineLayout = CreateTerrainPipelineLayout();
        _skyPipeline = CreateSkyPipeline();
        _terrainPipeline = CreateTerrainPipeline();
        _terrainWireHiddenPipeline = CreateTerrainWirePipeline(depthTest: false);
        _terrainWireVisiblePipeline = CreateTerrainWirePipeline(depthTest: true);
        _terrainGpuWireHiddenPipeline = CreateTerrainGpuRegularWirePipeline(depthTest: false);
        _terrainGpuWireVisiblePipeline = CreateTerrainGpuRegularWirePipeline(depthTest: true);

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

        if (TerrainGpuSourceSampleBlock.CaptureEnabled &&
            !TerrainGpuSourceSampleBlock.MeshEnabled)
        {
            _terrainGpuSdfClassifier = new TerrainGpuSdfClassifier(_device, _allocator);
            TerrainDiagnostics.Gpu(
                "GPU_SDF_CLASSIFIER enabled; CPU Transvoxel remains authoritative");
        }

        if (_terrainGpuBatchMesher is not null)
            TerrainDiagnostics.Gpu(
                "GPU_REGULAR_TRANSVOXEL enabled; CPU SDF sampling and transition faces remain active");

        InitializeGpuTimestampQueries();
    }

}
