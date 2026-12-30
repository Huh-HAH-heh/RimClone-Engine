using System.Diagnostics;
using Brutal;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;
using RimClone.Engine.Diagnostics;

namespace RimClone.Engine.Graphics;

internal sealed unsafe partial class VulkanTerrainRenderer
{
    private VkImage _entityPbrBaseColorImage;
    private VmaAllocation _entityPbrBaseColorAllocation;
    private VkImageView _entityPbrBaseColorView;
    private bool _entityPbrBaseColorCreated;

    private VkImage _entityPbrNormalImage;
    private VmaAllocation _entityPbrNormalAllocation;
    private VkImageView _entityPbrNormalView;
    private bool _entityPbrNormalCreated;

    private VkImage _entityPbrSurfaceImage;
    private VmaAllocation _entityPbrSurfaceAllocation;
    private VkImageView _entityPbrSurfaceView;
    private bool _entityPbrSurfaceCreated;

    private VkImage _entityPbrEmissiveImage;
    private VmaAllocation _entityPbrEmissiveAllocation;
    private VkImageView _entityPbrEmissiveView;
    private bool _entityPbrEmissiveCreated;

    private VkSampler _entityPbrSampler;
    private bool _entityPbrSamplerCreated;
    private int _entityPbrLayerCount;

    private VkImageView[] EntityPbrTextureViews =>
    [
        _entityPbrBaseColorView,
        _entityPbrNormalView,
        _entityPbrSurfaceView,
        _entityPbrEmissiveView
    ];

    private void CreateEntityPbrTextureResources()
    {
        if (_entityPbrBaseColorCreated)
            return;

        long started = Stopwatch.GetTimestamp();
        EntityPbrTextureSet textures = EntityPbrTextureGenerator.Build(_entityMeshAssets);
        _entityPbrLayerCount = textures.LayerCount;

        var commandBuffers = new CommandBuffer[1];
        _device.AllocateCommandBuffers(
            new VkCommandBufferAllocateInfo
            {
                CommandPool = _commandPool,
                Level = VkCommandBufferLevel.Primary
            },
            commandBuffers);

        try
        {
            CommandBuffer upload = commandBuffers[0];

            (_entityPbrBaseColorImage, _entityPbrBaseColorAllocation, _entityPbrBaseColorView) =
                CreateEntityPbrArray(
                    textures.BaseColor,
                    VkFormat.R8G8B8A8SRGB,
                    "entity-pbr-base-color-srgb",
                    upload);
            _entityPbrBaseColorCreated = true;

            (_entityPbrNormalImage, _entityPbrNormalAllocation, _entityPbrNormalView) =
                CreateEntityPbrArray(
                    textures.Normal,
                    VkFormat.R8G8B8A8UNorm,
                    "entity-pbr-normal-linear",
                    upload);
            _entityPbrNormalCreated = true;

            (_entityPbrSurfaceImage, _entityPbrSurfaceAllocation, _entityPbrSurfaceView) =
                CreateEntityPbrArray(
                    textures.MetallicRoughness,
                    VkFormat.R8G8B8A8UNorm,
                    "entity-pbr-metallic-roughness-linear",
                    upload);
            _entityPbrSurfaceCreated = true;

            (_entityPbrEmissiveImage, _entityPbrEmissiveAllocation, _entityPbrEmissiveView) =
                CreateEntityPbrArray(
                    textures.Emissive,
                    VkFormat.R8G8B8A8SRGB,
                    "entity-pbr-emissive-srgb",
                    upload);
            _entityPbrEmissiveCreated = true;

            _entityPbrSampler = _device.CreateSampler(
                new VkSamplerCreateInfo
                {
                    MagFilter = VkFilter.Linear,
                    MinFilter = VkFilter.Linear,
                    MipmapMode = VkSamplerMipmapMode.Nearest,
                    AddressModeU = VkSamplerAddressMode.Repeat,
                    AddressModeV = VkSamplerAddressMode.Repeat,
                    AddressModeW = VkSamplerAddressMode.Repeat,
                    AnisotropyEnable = false,
                    MaxAnisotropy = 1f,
                    CompareEnable = false,
                    MinLod = 0f,
                    MaxLod = 0f,
                    BorderColor = VkBorderColor.FloatOpaqueBlack,
                    UnnormalizedCoordinates = false
                },
                null);
            _entityPbrSamplerCreated = true;

            TerrainDiagnostics.Bench(
                $"ENTITY_PBR_TEXTURES_READY layers={_entityPbrLayerCount} " +
                $"size={EntityPbrTextureGenerator.TextureSize} " +
                $"bytes={textures.TotalBytes:N0} " +
                $"elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}");
        }
        catch
        {
            DestroyEntityPbrTextureResources();
            throw;
        }
        finally
        {
            VkCommandBuffer commandBuffer = commandBuffers[0].Handle;
            _device.PInvoke.vkFreeCommandBuffers.Invoke(
                _device.Handle,
                _commandPool,
                1,
                &commandBuffer);
        }
    }

    private (VkImage Image, VmaAllocation Allocation, VkImageView View) CreateEntityPbrArray(
        ReadOnlySpan<byte> pixels,
        VkFormat format,
        string imageName,
        CommandBuffer uploadCommandBuffer)
    {
        int expectedBytes = checked(
            EntityPbrTextureGenerator.BytesPerLayer * _entityPbrLayerCount);
        if (pixels.Length != expectedBytes)
            throw new ArgumentException(
                $"Entity PBR texture '{imageName}' has {pixels.Length} bytes; expected {expectedBytes}.",
                nameof(pixels));

        VkResult imageResult = _allocator.CreateImage(
            new VkImageCreateInfo
            {
                ImageType = VkImageType._2D,
                Format = format,
                Extent = new VkExtent3D
                {
                    Width = EntityPbrTextureGenerator.TextureSize,
                    Height = EntityPbrTextureGenerator.TextureSize,
                    Depth = 1
                },
                MipLevels = 1,
                ArrayLayers = _entityPbrLayerCount,
                Samples = VkSampleCountFlags._1Bit,
                Tiling = VkImageTiling.Optimal,
                Usage = VkImageUsageFlags.TransferDstBit | VkImageUsageFlags.SampledBit,
                SharingMode = VkSharingMode.Exclusive,
                InitialLayout = VkImageLayout.Undefined
            },
            new VmaAllocationCreateInfo { Usage = VmaMemoryUsage.Auto },
            out VkImage image,
            out VmaAllocation allocation,
            out _);
        if (imageResult != VkResult.Success)
            throw new InvalidOperationException(
                $"Entity PBR image '{imageName}' allocation failed: {imageResult}.");

        VkBuffer stagingBuffer = default;
        VmaAllocation stagingAllocation = default;
        bool stagingCreated = false;
        VkFence fence = default;
        bool fenceCreated = false;
        VkImageView imageView = default;
        bool imageViewCreated = false;

        try
        {
            stagingBuffer = CreateSparseUpdateStagingBuffer(pixels, out stagingAllocation);
            stagingCreated = true;

            VkImageSubresourceRange subresourceRange = new()
            {
                AspectMask = VkImageAspectFlags.ColorBit,
                BaseMipLevel = 0,
                LevelCount = 1,
                BaseArrayLayer = 0,
                LayerCount = _entityPbrLayerCount
            };
            VkImageMemoryBarrier toTransfer = new()
            {
                SrcAccessMask = VkAccessFlags.None,
                DstAccessMask = VkAccessFlags.TransferWriteBit,
                OldLayout = VkImageLayout.Undefined,
                NewLayout = VkImageLayout.TransferDstOptimal,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Image = image,
                SubresourceRange = subresourceRange
            };

            uploadCommandBuffer.Reset();
            uploadCommandBuffer.Begin(new VkCommandBufferBeginInfo
            {
                Flags = VkCommandBufferUsageFlags.OneTimeSubmitBit
            });
            uploadCommandBuffer.PipelineBarrier(
                VkPipelineStageFlags.TopOfPipeBit,
                VkPipelineStageFlags.TransferBit,
                VkDependencyFlags.None,
                [],
                [],
                [toTransfer]);

            VkBufferImageCopy[] regions = new VkBufferImageCopy[_entityPbrLayerCount];
            for (int layer = 0; layer < regions.Length; layer++)
            {
                regions[layer] = new VkBufferImageCopy
                {
                    BufferOffset = ByteSize.Of(checked(layer * EntityPbrTextureGenerator.BytesPerLayer)),
                    ImageSubresource = new VkImageSubresourceLayers
                    {
                        AspectMask = VkImageAspectFlags.ColorBit,
                        MipLevel = 0,
                        BaseArrayLayer = layer,
                        LayerCount = 1
                    },
                    ImageOffset = default,
                    ImageExtent = new VkExtent3D
                    {
                        Width = EntityPbrTextureGenerator.TextureSize,
                        Height = EntityPbrTextureGenerator.TextureSize,
                        Depth = 1
                    }
                };
            }

            fixed (VkBufferImageCopy* regionPointer = regions)
            {
                uploadCommandBuffer.PInvoke.vkCmdCopyBufferToImage.Invoke(
                    uploadCommandBuffer.Handle,
                    stagingBuffer,
                    image,
                    VkImageLayout.TransferDstOptimal,
                    regions.Length,
                    regionPointer);
            }

            VkImageMemoryBarrier toShaderRead = new()
            {
                SrcAccessMask = VkAccessFlags.TransferWriteBit,
                DstAccessMask = VkAccessFlags.ShaderReadBit,
                OldLayout = VkImageLayout.TransferDstOptimal,
                NewLayout = VkImageLayout.ShaderReadOnlyOptimal,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Image = image,
                SubresourceRange = subresourceRange
            };
            uploadCommandBuffer.PipelineBarrier(
                VkPipelineStageFlags.TransferBit,
                VkPipelineStageFlags.FragmentShaderBit,
                VkDependencyFlags.None,
                [],
                [],
                [toShaderRead]);
            uploadCommandBuffer.End();

            fence = _device.CreateFence(VkFenceCreateFlags.None, null);
            fenceCreated = true;
            _graphicsQueue.Submit([], [], [uploadCommandBuffer], [], fence);
            _device.WaitForFence(fence, -1);

            imageView = _device.CreateImageView(
                new VkImageViewCreateInfo
                {
                    Image = image,
                    ViewType = VkImageViewType._2DArray,
                    Format = format,
                    SubresourceRange = subresourceRange
                },
                null);
            imageViewCreated = true;

            return (image, allocation, imageView);
        }
        catch
        {
            if (fenceCreated)
                _device.WaitIdle();
            if (imageViewCreated)
                _device.DestroyImageView(imageView, null);
            _allocator.DestroyImage(image, allocation);
            throw;
        }
        finally
        {
            if (fenceCreated)
                _device.DestroyFence(fence, null);
            if (stagingCreated)
                _allocator.DestroyBuffer(stagingBuffer, stagingAllocation);
        }
    }

    private void DestroyEntityPbrTextureResources()
    {
        if (_entityPbrSamplerCreated)
        {
            _device.DestroySampler(_entityPbrSampler, null);
            _entityPbrSamplerCreated = false;
        }

        if (_entityPbrEmissiveCreated)
        {
            _device.DestroyImageView(_entityPbrEmissiveView, null);
            _allocator.DestroyImage(_entityPbrEmissiveImage, _entityPbrEmissiveAllocation);
            _entityPbrEmissiveCreated = false;
        }
        if (_entityPbrSurfaceCreated)
        {
            _device.DestroyImageView(_entityPbrSurfaceView, null);
            _allocator.DestroyImage(_entityPbrSurfaceImage, _entityPbrSurfaceAllocation);
            _entityPbrSurfaceCreated = false;
        }
        if (_entityPbrNormalCreated)
        {
            _device.DestroyImageView(_entityPbrNormalView, null);
            _allocator.DestroyImage(_entityPbrNormalImage, _entityPbrNormalAllocation);
            _entityPbrNormalCreated = false;
        }
        if (_entityPbrBaseColorCreated)
        {
            _device.DestroyImageView(_entityPbrBaseColorView, null);
            _allocator.DestroyImage(_entityPbrBaseColorImage, _entityPbrBaseColorAllocation);
            _entityPbrBaseColorCreated = false;
        }

        _entityPbrBaseColorImage = default;
        _entityPbrNormalImage = default;
        _entityPbrSurfaceImage = default;
        _entityPbrEmissiveImage = default;
        _entityPbrBaseColorView = default;
        _entityPbrNormalView = default;
        _entityPbrSurfaceView = default;
        _entityPbrEmissiveView = default;
        _entityPbrSampler = default;
        _entityPbrLayerCount = 0;
    }
}
