using System.Runtime.InteropServices;
using System.Numerics;
using Brutal.ImGuiApi;
using Brutal.ImGuiApi.Backends;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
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
        Vector4 detailBounds,
        float3 terrainColor,
        float4 backgroundColor,
        VulkanBackend guiBackend,
        ImDrawDataPtr drawData)
    {
        _device.WaitForFence(_frameFence, -1);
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

        Span<float> scenePushConstants = stackalloc float[16]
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
            (showHorizontalSlice ? 1f : 0f) + (useDetailedSurface ? 2f : 0f),
            detailBounds.X,
            detailBounds.Y,
            detailBounds.Z,
            detailBounds.W
        };

        _commandBuffer.PushConstants(
            _terrainPipelineLayout,
            VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
            0,
            MemoryMarshal.AsBytes(scenePushConstants));

        // The overview remains visible outside the locally refined X/Z window.
        DrawTerrainChunk(new TerrainChunkCoord(-1, -1, -1));

        if (useDetailedSurface)
        {
            foreach (TerrainChunkCoord coordinate in _terrainChunks.Keys)
            {
                if (coordinate.X >= 0 && coordinate.Y >= 0 && coordinate.Z >= 0)
                    DrawTerrainChunk(coordinate);
            }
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
