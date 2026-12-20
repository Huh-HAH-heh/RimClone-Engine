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
        _terrainGpuSdfClassifier?.Dispose();
        _terrainGpuSdfClassifier = null;
        foreach (FrameContext frame in _frames)
            frame.CompletedSerial = long.MaxValue;
        DestroyGpuTimestampQueries();

        foreach (GpuChunk chunk in _terrainChunks.Values)
        {
            _allocator.DestroyBuffer(chunk.Buffer, chunk.Allocation);
            _allocator.DestroyBuffer(chunk.IndexBuffer, chunk.IndexAllocation);
            if (chunk.HasWireBuffer)
                _allocator.DestroyBuffer(chunk.WireIndexBuffer, chunk.WireIndexAllocation);
        }
        _terrainChunks.Clear();
        DrainRetiredTerrainChunks(int.MaxValue);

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

        _device.DestroyPipeline(_terrainWireVisiblePipeline, null);
        _device.DestroyPipeline(_terrainWireHiddenPipeline, null);
        _device.DestroyPipeline(_terrainPipeline, null);
        _device.DestroyPipeline(_skyPipeline, null);
        _device.DestroyPipelineLayout(_terrainPipelineLayout, null);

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
