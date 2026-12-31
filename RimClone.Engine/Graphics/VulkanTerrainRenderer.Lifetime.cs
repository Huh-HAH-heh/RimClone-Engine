using Brutal.VulkanApi;
using Brutal.VulkanApi.Vma;

namespace RimClone.Engine.Graphics;

internal sealed unsafe partial class VulkanTerrainRenderer
{
    public void WaitIdle() => _device.WaitIdle();

    public void Dispose()
    {
        if (_disposed)
            return;

        _device.WaitIdle();
        ReleaseAllSparsePageUploads();
        DestroySkinnedEntityPass();
        DestroyEntityInstancedPass();
        DestroyTerrainVolumeBenchResources();

        foreach (FrameContext frame in _frames)
            frame.CompletedSerial = long.MaxValue;
        DestroyGpuTimestampQueries();

        foreach (FrameContext frame in _frames)
        {
            _device.DestroyFence(frame.Fence, null);
            _device.DestroySemaphore(frame.ImageAvailable, null);
            foreach (VkFramebuffer framebuffer in frame.Framebuffers)
                _device.DestroyFramebuffer(framebuffer, null);
            _device.DestroyImageView(frame.DepthView, null);
            _allocator.DestroyImage(frame.DepthImage, frame.DepthAllocation);
        }

        foreach (VkSemaphore semaphore in _renderFinished)
            _device.DestroySemaphore(semaphore, null);

        _device.DestroyCommandPool(_commandPool, null);
        _device.DestroyRenderPass(_renderPass, null);

        foreach (VkImageView imageView in _imageViews)
            _device.DestroyImageView(imageView, null);

        _device.DestroySwapchainKHR(_swapchain, null);
        _instance.DestroySurfaceKHR(_surface, null);

        _device.DestroyVmaAllocator(_allocator);
        _device.Dispose();
        _instance.Dispose();

        _disposed = true;
    }
}
