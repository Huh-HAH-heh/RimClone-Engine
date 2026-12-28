using System.Diagnostics;
using System.Runtime.InteropServices;

using Brutal;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;

using RimClone.Engine.Diagnostics;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.Graphics;

internal sealed unsafe partial class VulkanTerrainRenderer
{
    private VkImage _terrainPbrAlbedoImage;
    private VmaAllocation _terrainPbrAlbedoAllocation;
    private VkImageView _terrainPbrAlbedoView;
    private bool _terrainPbrAlbedoCreated;

    private VkImage _terrainPbrNormalImage;
    private VmaAllocation _terrainPbrNormalAllocation;
    private VkImageView _terrainPbrNormalView;
    private bool _terrainPbrNormalCreated;

    private VkImage _terrainPbrSurfaceImage;
    private VmaAllocation _terrainPbrSurfaceAllocation;
    private VkImageView _terrainPbrSurfaceView;
    private bool _terrainPbrSurfaceCreated;

    private VkSampler _terrainPbrSampler;
    private bool _terrainPbrSamplerCreated;
    private long _terrainPbrGpuBytes;

    private void InitializeTerrainPbrTextures()
    {
        long started = Stopwatch.GetTimestamp();
        TerrainPbrTextureSet textures = TerrainPbrTextureGenerator.Build();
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

            (_terrainPbrAlbedoImage, _terrainPbrAlbedoAllocation, _terrainPbrAlbedoView) =
                CreateTerrainPbrArray(
                    textures.Albedo,
                    VkFormat.R8G8B8A8Srgb,
                    "terrain-pbr-albedo-srgb",
                    upload);
            _terrainPbrAlbedoCreated = true;

            (_terrainPbrNormalImage, _terrainPbrNormalAllocation, _terrainPbrNormalView) =
                CreateTerrainPbrArray(
                    textures.Normal,
                    VkFormat.R8G8B8A8Unorm,
                    "terrain-pbr-normal-linear",
                    upload);
            _terrainPbrNormalCreated = true;

            (_terrainPbrSurfaceImage, _terrainPbrSurfaceAllocation, _terrainPbrSurfaceView) =
                CreateTerrainPbrArray(
                    textures.Surface,
                    VkFormat.R8G8B8A8Unorm,
                    "terrain-pbr-surface-linear",
                    upload);
            _terrainPbrSurfaceCreated = true;

            _terrainPbrSampler = _device.CreateSampler(
                new VkSamplerCreateInfo
                {
                    MagFilter = VkFilter.Linear,
                    MinFilter = VkFilter.Linear,
                    MipmapMode = VkSamplerMipmapMode.Linear,
                    AddressModeU = VkSamplerAddressMode.Repeat,
                    AddressModeV = VkSamplerAddressMode.Repeat,
                    AddressModeW = VkSamplerAddressMode.Repeat,
                    AnisotropyEnable = false,
                    MaxAnisotropy = 1f,
                    CompareEnable = false,
                    MinLod = 0f,
                    MaxLod = TerrainPbrTextureGenerator.MipLevels - 1,
                    BorderColor = VkBorderColor.FloatOpaqueBlack,
                    UnnormalizedCoordinates = false
                },
                null);
            _terrainPbrSamplerCreated = true;

            _terrainPbrGpuBytes = textures.TotalBytes;
            TerrainDiagnostics.Bench(
                $"TERRAIN_PBR_READY size={TerrainPbrTextureGenerator.TextureSize} " +
                $"layers={TerrainPbrTextureGenerator.LayerCount} " +
                $"mips={TerrainPbrTextureGenerator.MipLevels} " +
                $"pngOverrides={textures.LoadedPngLayers} " +
                $"gpuBytes={_terrainPbrGpuBytes:N0} " +
                $"elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}");
        }
        catch
        {
            DestroyTerrainPbrTextures();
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

    private (VkImage Image, VmaAllocation Allocation, VkImageView View) CreateTerrainPbrArray(
        ReadOnlySpan<byte> pixels,
        VkFormat format,
        string imageName,
        CommandBuffer uploadCommandBuffer)
    {
        if (pixels.Length != TerrainPbrTextureGenerator.BytesPerArray)
            throw new ArgumentException(
                $"PBR texture '{imageName}' has an invalid mip payload length.",
                nameof(pixels));

        VkResult imageResult = _allocator.CreateImage(
            new VkImageCreateInfo
            {
                ImageType = VkImageType._2D,
                Format = format,
                Extent = new VkExtent3D
                {
                    Width = TerrainPbrTextureGenerator.TextureSize,
                    Height = TerrainPbrTextureGenerator.TextureSize,
                    Depth = 1
                },
                MipLevels = TerrainPbrTextureGenerator.MipLevels,
                ArrayLayers = TerrainPbrTextureGenerator.LayerCount,
                Samples = VkSampleCountFlags._1Bit,
                Tiling = VkImageTiling.Optimal,
                Usage = VkImageUsageFlags.TransferDstBit | VkImageUsageFlags.SampledBit,
                SharingMode = VkSharingMode.Exclusive,
                InitialLayout = VkImageLayout.Undefined
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto
            },
            out VkImage image,
            out VmaAllocation allocation,
            out _);

        if (imageResult != VkResult.Success)
            throw new InvalidOperationException(
                $"Terrain PBR image '{imageName}' allocation failed: {imageResult}.");

        VkBuffer stagingBuffer = default;
        VmaAllocation stagingAllocation = default;
        bool stagingCreated = false;
        VkFence fence = default;
        bool fenceCreated = false;
        VkImageView imageView = default;
        bool imageViewCreated = false;

        try
        {
            stagingBuffer = CreateSparseUpdateStagingBuffer(
                pixels,
                out stagingAllocation);
            stagingCreated = true;

            VkImageSubresourceRange subresourceRange = new()
            {
                AspectMask = VkImageAspectFlags.ColorBit,
                BaseMipLevel = 0,
                LevelCount = TerrainPbrTextureGenerator.MipLevels,
                BaseArrayLayer = 0,
                LayerCount = TerrainPbrTextureGenerator.LayerCount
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

            VkBufferImageCopy[] copyRegions = BuildTerrainPbrCopyRegions();
            fixed (VkBufferImageCopy* regions = copyRegions)
            {
                uploadCommandBuffer.PInvoke.vkCmdCopyBufferToImage.Invoke(
                    uploadCommandBuffer.Handle,
                    stagingBuffer,
                    image,
                    VkImageLayout.TransferDstOptimal,
                    copyRegions.Length,
                    regions);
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

            TerrainDiagnostics.Bench(
                $"TERRAIN_PBR_IMAGE_READY name={imageName} format={format} " +
                $"bytes={pixels.Length:N0}");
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

    private static VkBufferImageCopy[] BuildTerrainPbrCopyRegions()
    {
        var regions = new VkBufferImageCopy[
            TerrainPbrTextureGenerator.MipLevels * TerrainPbrTextureGenerator.LayerCount];
        int regionIndex = 0;
        int mipOffset = 0;

        for (int mip = 0; mip < TerrainPbrTextureGenerator.MipLevels; mip++)
        {
            int mipSize = Math.Max(1, TerrainPbrTextureGenerator.TextureSize >> mip);
            int bytesPerLayer = checked(mipSize * mipSize * TerrainPbrTextureGenerator.BytesPerPixel);

            for (int layer = 0; layer < TerrainPbrTextureGenerator.LayerCount; layer++)
            {
                regions[regionIndex++] = new VkBufferImageCopy
                {
                    BufferOffset = new ByteSize64((ulong)(mipOffset + layer * bytesPerLayer)),
                    ImageSubresource = new VkImageSubresourceLayers
                    {
                        AspectMask = VkImageAspectFlags.ColorBit,
                        MipLevel = mip,
                        BaseArrayLayer = layer,
                        LayerCount = 1
                    },
                    ImageOffset = default,
                    ImageExtent = new VkExtent3D
                    {
                        Width = mipSize,
                        Height = mipSize,
                        Depth = 1
                    }
                };
            }

            mipOffset = checked(mipOffset + bytesPerLayer * TerrainPbrTextureGenerator.LayerCount);
        }

        return regions;
    }

    private void DestroyTerrainPbrTextures()
    {
        if (_terrainPbrSamplerCreated)
        {
            _device.DestroySampler(_terrainPbrSampler, null);
            _terrainPbrSamplerCreated = false;
        }

        if (_terrainPbrSurfaceCreated)
        {
            _device.DestroyImageView(_terrainPbrSurfaceView, null);
            _allocator.DestroyImage(_terrainPbrSurfaceImage, _terrainPbrSurfaceAllocation);
            _terrainPbrSurfaceCreated = false;
        }

        if (_terrainPbrNormalCreated)
        {
            _device.DestroyImageView(_terrainPbrNormalView, null);
            _allocator.DestroyImage(_terrainPbrNormalImage, _terrainPbrNormalAllocation);
            _terrainPbrNormalCreated = false;
        }

        if (_terrainPbrAlbedoCreated)
        {
            _device.DestroyImageView(_terrainPbrAlbedoView, null);
            _allocator.DestroyImage(_terrainPbrAlbedoImage, _terrainPbrAlbedoAllocation);
            _terrainPbrAlbedoCreated = false;
        }

        _terrainPbrAlbedoImage = default;
        _terrainPbrNormalImage = default;
        _terrainPbrSurfaceImage = default;
        _terrainPbrAlbedoView = default;
        _terrainPbrNormalView = default;
        _terrainPbrSurfaceView = default;
        _terrainPbrSampler = default;
        _terrainPbrGpuBytes = 0;
    }
}