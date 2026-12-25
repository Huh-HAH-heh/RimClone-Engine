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

        _terrainGpuBufferArena.SubmitPendingUploads();
        _device.WaitIdle();
        _terrainGpuDrawCuller?.Dispose();
        _terrainGpuDrawCuller = null;
        _terrainGpuBatchMesher?.Dispose();
        _terrainGpuBatchMesher = null;
        _terrainGpuLodSelector?.Dispose();
        _terrainGpuLodSelector = null;
        _terrainGpuSdfClassifier?.Dispose();
        _terrainGpuSdfClassifier = null;
        foreach (FrameContext frame in _frames)
            frame.CompletedSerial = long.MaxValue;
        DestroyGpuTimestampQueries();

        foreach (GpuChunk pending in _pendingTerrainChunkReplacements.Values)
            RetireTerrainChunk(pending);
        _pendingTerrainChunkReplacements.Clear();
        _terrainChunks.Clear();
        DrainRetiredTerrainChunks(int.MaxValue);
        _terrainGpuBufferArena.Dispose();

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

        _device.DestroyPipeline(_terrainGpuWireVisiblePipeline, null);
        _device.DestroyPipeline(_terrainGpuWireHiddenPipeline, null);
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
