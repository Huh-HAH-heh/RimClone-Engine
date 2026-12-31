using System.Diagnostics;
using System.Numerics;

using Brutal.ImGuiApi;
using Brutal.ImGuiApi.Backends;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;

using RimClone.Engine.Characters;
using RimClone.Engine.Diagnostics;
using RimClone.Engine.Simulation;
using RimClone.Engine.Terrain;
using RimClone.Engine.WorldEnvironment;

namespace RimClone.Engine.Graphics;

internal sealed unsafe partial class VulkanTerrainRenderer
{
    public void RenderFrame(
        float yaw,
        float pitch,
        float cameraDistance,
        float cameraFovDegrees,
        float3 cameraTarget,
        float sectionHeightMeters,
        bool showHorizontalSlice,
        int terrainVisualDiagnosticMode,
        Vector4 brushPreview,
        float3 terrainColor,
        float4 backgroundColor,
        EnvironmentFrameState environment,
        VulkanBackend guiBackend,
        ImDrawDataPtr drawData,
        TerrainVolumeBenchMode volumeBenchMode,
        ReadOnlySpan<EntityRenderData> entityInstances,
        ReadOnlySpan<HumanoidRenderInstance> humanoidInstances,
        ReadOnlySpan<Matrix4x4> humanoidBoneMatrices,
        bool aiVisionEnabled)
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

        if (_lastReportedTerrainRenderMode != (int)volumeBenchMode)
        {
            _lastReportedTerrainRenderMode = (int)volumeBenchMode;
            TerrainDiagnostics.Gpu(
                $"TERRAIN_RENDER_ROUTE backend={volumeBenchMode} route=volume-raymarch " +
                $"legacyMeshDrawCalls=0 volumePipelineReady={TerrainBenchSparseReady}");
        }

        _frameFenceWaitTicks += fenceWaitTicks;
        _frameFenceWaitMaxTicks = Math.Max(_frameFenceWaitMaxTicks, fenceWaitTicks);
        if (++_frameFenceWaitFrames >= 120)
        {
            TerrainDiagnostics.Gpu(
                $"FRAME_FENCE_WINDOW frames={_frameFenceWaitFrames} " +
                $"avg={_frameFenceWaitTicks * 1000d / Stopwatch.Frequency / _frameFenceWaitFrames:0.###}ms " +
                $"max={_frameFenceWaitMaxTicks * 1000d / Stopwatch.Frequency:0.###}ms " +
                $"present={PresentModeName} vsync={VSyncEnabled}");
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
        RecordPendingSparsePageUploads(frame);
        ResetGpuTimestampQueries(frame);
        int preparedEntityCount = PrepareEntityInstancedPass(
            _commandBuffer, _frameIndex, entityInstances);
        int preparedSkinnedEntityCount = PrepareSkinnedEntityPass(
            _commandBuffer, _frameIndex, humanoidInstances, humanoidBoneMatrices);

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
        long terrainStarted = Stopwatch.GetTimestamp();
        WriteGpuTimestamp(frame, GpuTimestampTerrainStart, VkPipelineStageFlags.BottomOfPipeBit);

        bool volumeDrawn = DrawTerrainVolumeBench(
            _commandBuffer,
            volumeBenchMode,
            yaw,
            pitch,
            cameraDistance,
            cameraFovDegrees,
            new Vector3(cameraTarget.X, cameraTarget.Y, cameraTarget.Z),
            sectionHeightMeters,
            showHorizontalSlice,
            terrainVisualDiagnosticMode,
            brushPreview,
            new Vector3(terrainColor.X, terrainColor.Y, terrainColor.Z),
            new Vector3(backgroundColor.X, backgroundColor.Y, backgroundColor.Z),
            environment.Sun.DirectionToSun,
            environment.Sun.DirectIntensity);

        WriteGpuTimestamp(frame, GpuTimestampTerrainEnd, VkPipelineStageFlags.BottomOfPipeBit);
        TerrainDiagnostics.RecordStage(TerrainProfileStage.TerrainCommandRecord, terrainStarted);

        if (!volumeDrawn && _lastLoggedVolumeUnavailableMode != (int)volumeBenchMode)
        {
            _lastLoggedVolumeUnavailableMode = (int)volumeBenchMode;
            TerrainDiagnostics.Gpu($"SPARSE_BRICK_PIPELINE_NOT_READY mode={volumeBenchMode}");
        }
        else if (volumeDrawn)
        {
            _lastLoggedVolumeUnavailableMode = int.MinValue;
        }

        WriteGpuTimestamp(frame, GpuTimestampOverlayEnd, VkPipelineStageFlags.BottomOfPipeBit);
        if ((_recordingFrameSerial % 120) == 1)
        {
            TerrainDiagnostics.Gpu(
                $"TERRAIN_FRAME_ROUTE serial={_recordingFrameSerial} backend={volumeBenchMode} " +
                $"route=volume-raymarch fullscreenDraws={(volumeDrawn ? 1 : 0)} " +
                $"diagnosticMode={terrainVisualDiagnosticMode} " +
                $"volumeStorageReady={TerrainBenchSparseReady}");
        }

        DrawEntityInstancedPass(
            _commandBuffer,
            _frameIndex,
            preparedEntityCount,
            yaw,
            pitch,
            cameraDistance,
            cameraFovDegrees,
            new Vector3(cameraTarget.X, cameraTarget.Y, cameraTarget.Z),
            aiVisionEnabled,
            environment.Sun.DirectionToSun,
            environment.Sun.DirectIntensity);

        DrawSkinnedEntityPass(
            _commandBuffer,
            _frameIndex,
            preparedSkinnedEntityCount,
            yaw,
            pitch,
            cameraDistance,
            cameraFovDegrees,
            new Vector3(cameraTarget.X, cameraTarget.Y, cameraTarget.Z),
            aiVisionEnabled,
            environment.Sun.DirectionToSun,
            environment.Sun.DirectIntensity);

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
