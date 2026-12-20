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

        // CPU preview preparation never touches Vulkan resources, but finish it
        // before releasing the packets and renderer-owned state it references.
        if (_fastLodPreviewTask is Task<FastLodPreviewBatch> pendingPreview)
        {
            try { pendingPreview.GetAwaiter().GetResult(); }
            catch { /* Preview failures are reported during normal frame processing. */ }
        }
        _fastLodPreviewTask = null;
        _fastLodPreviewOutputs = null;

        _device.WaitIdle();

        foreach (GpuChunk chunk in _terrainChunks.Values)
        {
            _allocator.DestroyBuffer(chunk.Buffer, chunk.Allocation);
            _allocator.DestroyBuffer(chunk.IndexBuffer, chunk.IndexAllocation);
            if (chunk.HasWireBuffer)
                _allocator.DestroyBuffer(chunk.WireIndexBuffer, chunk.WireIndexAllocation);
        }
        _terrainChunks.Clear();
        DrainRetiredTerrainChunks(int.MaxValue);

        _device.DestroyFence(_frameFence, null);
        _device.DestroySemaphore(_imageAvailable, null);
        foreach (VkSemaphore semaphore in _renderFinished)
            _device.DestroySemaphore(semaphore, null);

        _device.DestroyCommandPool(_commandPool, null);

        _device.DestroyPipeline(_terrainWireVisiblePipeline, null);
        _device.DestroyPipeline(_terrainWireHiddenPipeline, null);
        _device.DestroyPipeline(_terrainPipeline, null);
        _device.DestroyPipeline(_skyPipeline, null);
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
}
