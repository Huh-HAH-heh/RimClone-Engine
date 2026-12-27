using System.Diagnostics;
using System.Numerics;

using Brutal.ImGuiApi;
using Brutal.ImGuiApi.Backends;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;

using RimClone.Engine.Diagnostics;
using RimClone.Engine.Terrain;
using RimClone.Engine.WorldEnvironment;

namespace RimClone.Engine.Graphics;

internal sealed unsafe partial class VulkanTerrainRenderer
{
    public void RenderFrame(
        float yaw,
        float pitch,
        float cameraDistance,
        float aspectRatio,
        float3 cameraTarget,
        float sectionHeightMeters,
        bool showHorizontalSlice,
        bool showSurfaceNormals,
        bool highlightBackfaces,
        Vector4 brushPreview,
        float3 terrainColor,
        float4 backgroundColor,
        EnvironmentFrameState environment,
        VulkanBackend guiBackend,
        ImDrawDataPtr drawData,
        TerrainVolumeBenchMode volumeBenchMode)
    {
        FrameContext frame = _frames[_frameIndex];
        long fenceStarted = Stopwatch.GetTimestamp();
        _device.WaitForFence(frame.Fence, -1);
        ReleaseCompletedSparsePageUploads(frame);
        long fenceWaitTicks = Stopwatch.GetTimestamp() - fenceStarted;
        TerrainDiagnostics.RecordStage(TerrainProfileStage.FrameFenceWait, fenceStarted);

        frame.CompletedSerial = frame.SubmittedSerial;
        ReadGpuTimestampResults(frame);
        _recordingFrameSerial = ++_nextFrameSerial;
        _commandBuffer = frame.CommandBuffer;

        if (_lastReportedTerrainRenderMode != -1)
        {
            _lastReportedTerrainRenderMode = -1;
            TerrainDiagnostics.Gpu(
                "TERRAIN_RENDER_DISABLED route=none sourceSnapshot=off gpuTerrainUploads=off");
        }

        _frameFenceWaitTicks += fenceWaitTicks;
        _frameFenceWaitMaxTicks = Math.Max(_frameFenceWaitMaxTicks, fenceWaitTicks);
        if (++_frameFenceWaitFrames >= 120)
        {
            TerrainDiagnostics.Gpu(
                $"FRAME_FENCE_WINDOW frames={_frameFenceWaitFrames} " +
                $"avg={_frameFenceWaitTicks * 1000d / Stopwatch.Frequency / _frameFenceWaitFrames:0.###}ms " +
                $"max={_frameFenceWaitMaxTicks * 1000d / Stopwatch.Frequency:0.###}ms present=FIFO");
            _frameFenceWaitTicks = 0;
            _frameFenceWaitMaxTicks = 0;
            _frameFenceWaitFrames = 0;
        }
        else if (fenceWaitTicks * 1000d / Stopwatch.Frequency >= 16.7d)
        {
            TerrainDiagnostics.Gpu(
                $"FRAME_FENCE_STALL elapsed={fenceWaitTicks * 1000d / Stopwatch.Frequency:0.###}ms");
        }

        _device.AcquireNextImageKHR(
            _swapchain, -1, frame.ImageAvailable, VkFence.NullHandle, out int imageIndex);

        _device.ResetFences([frame.Fence]);
        _commandBuffer.Reset();
        _commandBuffer.Begin(new VkCommandBufferBeginInfo
        {
            Flags = VkCommandBufferUsageFlags.OneTimeSubmitBit
        });
        ResetGpuTimestampQueries(frame);

        WriteGpuTimestamp(frame, GpuTimestampFrameStart, VkPipelineStageFlags.TopOfPipeBit);
        WriteGpuTimestamp(frame, GpuTimestampSkyStart, VkPipelineStageFlags.BottomOfPipeBit);
        WriteGpuTimestamp(frame, GpuTimestampSkyEnd, VkPipelineStageFlags.BottomOfPipeBit);

        VkClearValue* clearValues = stackalloc VkClearValue[2];
        clearValues[0] = new VkClearColorValue { Float32 = backgroundColor };
        clearValues[1] = new VkClearDepthStencilValue { Depth = 1f, Stencil = 0 };

        _commandBuffer.BeginRenderPass(
            new VkRenderPassBeginInfo
            {
                RenderPass = _renderPass,
                Framebuffer = frame.Framebuffers[imageIndex],
                RenderArea = new VkRect2D(_extent),
                ClearValueCount = 2,
                ClearValues = clearValues
            },
            VkSubpassContents.Inline);

        WriteGpuTimestamp(frame, GpuTimestampOverlayStart, VkPipelineStageFlags.BottomOfPipeBit);
        WriteGpuTimestamp(frame, GpuTimestampTerrainStart, VkPipelineStageFlags.BottomOfPipeBit);
        WriteGpuTimestamp(frame, GpuTimestampTerrainEnd, VkPipelineStageFlags.BottomOfPipeBit);
        WriteGpuTimestamp(frame, GpuTimestampOverlayEnd, VkPipelineStageFlags.BottomOfPipeBit);

        WriteGpuTimestamp(frame, GpuTimestampGuiStart, VkPipelineStageFlags.BottomOfPipeBit);
        guiBackend.RenderDrawData(drawData, _commandBuffer);
        WriteGpuTimestamp(frame, GpuTimestampGuiEnd, VkPipelineStageFlags.BottomOfPipeBit);

        _commandBuffer.EndRenderPass();
        WriteGpuTimestamp(frame, GpuTimestampFrameEnd, VkPipelineStageFlags.BottomOfPipeBit);
        _commandBuffer.End();

        VkSemaphore signalSemaphore = _renderFinished[imageIndex];
        _graphicsQueue.Submit(
            [frame.ImageAvailable],
            [VkPipelineStageFlags.ColorAttachmentOutputBit],
            [_commandBuffer],
            [signalSemaphore],
            frame.Fence);
        frame.SubmittedVolumeBenchMode = volumeBenchMode;
        frame.SubmittedSerial = _recordingFrameSerial;

        int presentIndex = imageIndex;
        VkSwapchainKHR swapchain = _swapchain;
        _graphicsQueue.PresentKHR(
            new VkPresentInfoKHR
            {
                WaitSemaphoreCount = 1,
                WaitSemaphores = &signalSemaphore,
                SwapchainCount = 1,
                Swapchains = &swapchain,
                ImageIndices = &presentIndex
            });

        _frameIndex = (_frameIndex + 1) % FramesInFlight;
    }
}
