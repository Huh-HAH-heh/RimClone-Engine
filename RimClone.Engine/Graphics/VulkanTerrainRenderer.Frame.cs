using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Numerics;
using Brutal.ImGuiApi;
using Brutal.ImGuiApi.Backends;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using RimClone.Engine.Diagnostics;
using RimClone.Engine.Terrain;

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
        bool useDetailedSurface,
        bool showTriangleWireframe,
        Vector4 detailBounds,
        Vector2 detailYBounds,
        Vector4 brushPreview,
        float3 terrainColor,
        float4 backgroundColor,
        VulkanBackend guiBackend,
        ImDrawDataPtr drawData)
    {
        long fenceStarted = Stopwatch.GetTimestamp();
        _device.WaitForFence(_frameFence, -1);
        double fenceWaitMs = Stopwatch.GetElapsedTime(fenceStarted).TotalMilliseconds;
        if (fenceWaitMs >= 1d)
            TerrainDiagnostics.Gpu($"FRAME_FENCE_WAIT elapsed={fenceWaitMs:0.###}ms");
        if (showTriangleWireframe)
            EnsureTerrainWireBuffers(useDetailedSurface);
        _device.ResetFences([_frameFence]);

        _device.AcquireNextImageKHR(
            _swapchain,
            -1,
            _imageAvailable,
            VkFence.NullHandle,
            out int imageIndex);

        _commandBuffer.Reset();
        _commandBuffer.Begin(new VkCommandBufferBeginInfo
        {
            Flags = VkCommandBufferUsageFlags.OneTimeSubmitBit
        });

        VkClearValue* clearValues = stackalloc VkClearValue[2];
        clearValues[0] = new VkClearColorValue
        {
            Float32 = backgroundColor
        };
        clearValues[1] = new VkClearDepthStencilValue
        {
            Depth = 1.0f,
            Stencil = 0
        };

        _commandBuffer.BeginRenderPass(
            new VkRenderPassBeginInfo
            {
                RenderPass = _renderPass,
                Framebuffer = _framebuffers[imageIndex],
                RenderArea = new VkRect2D(_extent),
                ClearValueCount = 2,
                ClearValues = clearValues
            },
            VkSubpassContents.Inline);

        Span<float> scenePushConstants = stackalloc float[24]
        {
            yaw,
            pitch,
            cameraDistance,
            aspectRatio,
            cameraTarget.X,
            cameraTarget.Y,
            cameraTarget.Z,
            sectionHeightMeters,
            terrainColor.X,
            terrainColor.Y,
            terrainColor.Z,
            (showHorizontalSlice ? 1f : 0f) +
                (useDetailedSurface ? 2f : 0f) +
                (brushPreview.W > 0f ? 16f : 0f),
            detailBounds.X,
            detailBounds.Y,
            detailBounds.Z,
            detailBounds.W,
            detailYBounds.X,
            detailYBounds.Y,
            0f,
            0f,
            brushPreview.X,
            brushPreview.Y,
            brushPreview.Z,
            brushPreview.W
        };

        _commandBuffer.PushConstants(
            _terrainPipelineLayout,
            VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
            0,
            MemoryMarshal.AsBytes(scenePushConstants));

        // The overview remains visible outside the locally refined 3D volume.
        DrawTerrainChunk(new TerrainChunkCoord(-1, -1, -1));

        if (useDetailedSurface)
        {
            // Bit 1 clips the coarse overview only. Clear it before drawing
            // the fine tiles; otherwise the fragment shader rejects both
            // meshes and leaves a rectangular hole after the detail build.
            scenePushConstants[11] =
                (showHorizontalSlice ? 1f : 0f) +
                (brushPreview.W > 0f ? 16f : 0f);
            _commandBuffer.PushConstants(
                _terrainPipelineLayout,
                VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                0,
                MemoryMarshal.AsBytes(scenePushConstants));

            foreach (TerrainChunkCoord coordinate in _terrainChunks.Keys)
            {
                if (coordinate.X >= 0 && coordinate.Y >= 0 && coordinate.Z >= 0)
                    DrawTerrainChunk(coordinate);
            }
        }

        TerrainChunkCoord markerCoordinate = TerrainEditMarkerBuilder.ChunkCoordinate;
        if (_terrainChunks.ContainsKey(markerCoordinate))
        {
            // Markers are independent overlay geometry and must not be hidden
            // by the overview/detail replacement clip. Keep horizontal section.
            float terrainFlags = scenePushConstants[11];
            scenePushConstants[11] = showHorizontalSlice ? 1f : 0f;
            _commandBuffer.PushConstants(
                _terrainPipelineLayout,
                VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                0,
                MemoryMarshal.AsBytes(scenePushConstants));
            DrawTerrainChunk(markerCoordinate);

            scenePushConstants[11] = terrainFlags;
            _commandBuffer.PushConstants(
                _terrainPipelineLayout,
                VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                0,
                MemoryMarshal.AsBytes(scenePushConstants));
        }

        if (showTriangleWireframe)
        {
            float baseFlags = scenePushConstants[11];
            float overviewClip = useDetailedSurface ? 2f : 0f;

            // Overview wireframe keeps the detail-window clip; fine wireframe
            // must not inherit it.
            scenePushConstants[11] = baseFlags + overviewClip + 4f;
            _commandBuffer.PushConstants(
                _terrainPipelineLayout,
                VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                0,
                MemoryMarshal.AsBytes(scenePushConstants));
            DrawTerrainWireframeOverview(_terrainWireHiddenPipeline);

            scenePushConstants[11] = baseFlags + 4f;
            _commandBuffer.PushConstants(
                _terrainPipelineLayout,
                VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                0,
                MemoryMarshal.AsBytes(scenePushConstants));
            DrawTerrainWireframeDetails(_terrainWireHiddenPipeline, useDetailedSurface);

            scenePushConstants[11] = baseFlags + overviewClip + 12f;
            _commandBuffer.PushConstants(
                _terrainPipelineLayout,
                VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                0,
                MemoryMarshal.AsBytes(scenePushConstants));
            DrawTerrainWireframeOverview(_terrainWireVisiblePipeline);

            scenePushConstants[11] = baseFlags + 12f;
            _commandBuffer.PushConstants(
                _terrainPipelineLayout,
                VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                0,
                MemoryMarshal.AsBytes(scenePushConstants));
            DrawTerrainWireframeDetails(_terrainWireVisiblePipeline, useDetailedSurface);
        }

        guiBackend.RenderDrawData(drawData, _commandBuffer);

        _commandBuffer.EndRenderPass();
        _commandBuffer.End();

        VkSemaphore signalSemaphore = _renderFinished[imageIndex];
        _graphicsQueue.Submit(
            [_imageAvailable],
            [VkPipelineStageFlags.ColorAttachmentOutputBit],
            [_commandBuffer],
            [signalSemaphore],
            _frameFence);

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
    }
}
