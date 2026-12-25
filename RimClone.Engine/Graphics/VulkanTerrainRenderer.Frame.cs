using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Numerics;
using Brutal.ImGuiApi;
using Brutal.ImGuiApi.Backends;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using RimClone.Engine.Diagnostics;
using RimClone.Engine.WorldEnvironment;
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
        int maximumLod,
        float targetErrorPixels,
        bool coarseLodBootstrap,
        long lodSourceVersion,
        float sectionHeightMeters,
        bool showHorizontalSlice,
        bool useDetailedSurface,
        bool showTriangleWireframe,
        float triangleWireframeRadiusMeters,
        Vector4 detailBounds,
        Vector2 detailYBounds,
        Vector4 brushPreview,
        float3 terrainColor,
        float4 backgroundColor,
        EnvironmentFrameState environment,
        VulkanBackend guiBackend,
        ImDrawDataPtr drawData)
    {
        FrameContext frame = _frames[_frameIndex];
        long fenceStarted = Stopwatch.GetTimestamp();
        _device.WaitForFence(frame.Fence, -1);
        long fenceWaitTicks = Stopwatch.GetTimestamp() - fenceStarted;
        TerrainDiagnostics.RecordStage(
            TerrainProfileStage.FrameFenceWait,
            fenceStarted);

        frame.CompletedSerial = frame.SubmittedSerial;
        _terrainGpuLodSelector?.CompleteFrame(_frameIndex, frame.CompletedSerial);
        ReadGpuTimestampResults(frame);
        TerrainGpuMeshCompletion gpuMeshCompletion =
            _terrainGpuBatchMesher?.CompleteFrame(_frameIndex) ?? default;
        ActivateReadyTerrainChunkReplacements();
        _gpuVertexBytes += gpuMeshCompletion.VertexBytes;
        _gpuVertexCount += gpuMeshCompletion.VertexCount;
        _gpuTriangleCount += gpuMeshCompletion.TriangleCount;
        _terrainGpuSdfClassifier?.CompleteFrame(_frameIndex);
        bool terrainUploadsCanRecycle = _terrainGpuBufferArena.Poll();
        if (terrainUploadsCanRecycle)
            _terrainGpuBatchMesher?.TrimSourceTablesAfterUploads();
        _recordingFrameSerial = ++_nextFrameSerial;
        _commandBuffer = frame.CommandBuffer;

        long previewDrainStarted = TerrainDiagnostics.BeginStage();
        DrainFastLodPreviewPreparation();
        TerrainDiagnostics.RecordStage(
            TerrainProfileStage.PreviewQueueDrain,
            previewDrainStarted);
        _frameFenceWaitTicks += fenceWaitTicks;
        _frameFenceWaitMaxTicks = Math.Max(_frameFenceWaitMaxTicks, fenceWaitTicks);
        if (++_frameFenceWaitFrames >= 120)
        {
            TerrainDiagnostics.Gpu(
                $"FRAME_FENCE_WINDOW frames={_frameFenceWaitFrames} " +
                $"avg={_frameFenceWaitTicks * 1000d / Stopwatch.Frequency / _frameFenceWaitFrames:0.###}ms " +
                $"max={_frameFenceWaitMaxTicks * 1000d / Stopwatch.Frequency:0.###}ms " +
                $"present=FIFO");
            _frameFenceWaitTicks = 0;
            _frameFenceWaitMaxTicks = 0;
            _frameFenceWaitFrames = 0;
        }
        else if (fenceWaitTicks * 1000d / Stopwatch.Frequency >= 16.7d)
        {
            TerrainDiagnostics.Gpu(
                $"FRAME_FENCE_STALL elapsed={fenceWaitTicks * 1000d / Stopwatch.Frequency:0.###}ms");
        }
        TerrainCameraFrustum frustum = TerrainCameraFrustum.Create(
            new Vector3(cameraTarget.X, cameraTarget.Y, cameraTarget.Z),
            yaw, pitch, cameraDistance, aspectRatio);

        Vector3 lodCameraPosition = new(
            cameraTarget.X - MathF.Sin(yaw) * cameraDistance * MathF.Cos(pitch),
            cameraTarget.Y + MathF.Sin(pitch) * cameraDistance,
            cameraTarget.Z + MathF.Cos(yaw) * cameraDistance * MathF.Cos(pitch));
        _terrainGpuLodSelector?.PrepareFrame(
            _frameIndex,
            lodCameraPosition,
            Math.Max(1, _extent.Height),
            2f * MathF.Atan(1f / 2.25f),
            targetErrorPixels,
            maximumLod,
            coarseLodBootstrap,
            sourceVersion: lodSourceVersion);

        float planetRadius = MathF.Max(environment.RegionFrame.RadiusMeters, 1f);
        float maximumRegionDistance =
            MathF.Sqrt(2f) * TerrainWorldData.WorldHalfSizeMeters;
        float curvatureAngle = maximumRegionDistance / planetRadius;
        float halfCurvatureSine = MathF.Sin(curvatureAngle * 0.5f);
        float curvatureSag =
            2f * planetRadius * halfCurvatureSine * halfCurvatureSine;
        float horizontalCompression =
            maximumRegionDistance - planetRadius * MathF.Sin(curvatureAngle);
        float altitudeDrift =
            TerrainWorldData.WorldHeightMeters * maximumRegionDistance / planetRadius;
        float curvatureCullingExpansion =
            MathF.Max(0f, curvatureSag + horizontalCompression + altitudeDrift + 0.1f);
        float wireframeRadius = Math.Clamp(
            triangleWireframeRadiusMeters, 25f, 5000f);
        float cameraHorizontalOffset = cameraDistance * MathF.Cos(pitch);
        Vector2 wireframeCameraXZ = new(
            cameraTarget.X - MathF.Sin(yaw) * cameraHorizontalOffset,
            cameraTarget.Z + MathF.Cos(yaw) * cameraHorizontalOffset);
        // The CPU broad phase uses uncurved chunk bounds; double the curvature
        // allowance so it can never hide a chunk the exact shader-space radius includes.
        float wireframeChunkRadius =
            wireframeRadius + curvatureCullingExpansion * 2f + 1f;

        if (showTriangleWireframe)
            EnsureTerrainWireBuffers(
                useDetailedSurface, frustum, _terrainFrustumCulling,
                curvatureCullingExpansion, wireframeCameraXZ,
                wireframeChunkRadius);
        _device.AcquireNextImageKHR(
            _swapchain,
            -1,
            frame.ImageAvailable,
            VkFence.NullHandle,
            out int imageIndex);

        // Reset only after a swapchain image was successfully acquired. An
        // out-of-date acquire must not leave this slot with an unsignaled fence.
        _device.ResetFences([frame.Fence]);
        _commandBuffer.Reset();
        _commandBuffer.Begin(new VkCommandBufferBeginInfo
        {
            Flags = VkCommandBufferUsageFlags.OneTimeSubmitBit
        });
        ResetGpuTimestampQueries(frame);
        WriteGpuTimestamp(frame, GpuTimestampFrameStart, VkPipelineStageFlags.TopOfPipeBit);

        // Assemble contiguous node/sample SSBOs before submitting the staging
        // queue; the following compute command buffer consumes the whole batch.
        _terrainGpuBatchMesher?.PrepareNext(_frameIndex);
        bool submittedTerrainUploads = _terrainGpuBufferArena.SubmitPendingUploads();
        if (submittedTerrainUploads)
        {
            VkMemoryBarrier terrainUploadBarrier = new()
            {
                SrcAccessMask = VkAccessFlags.TransferWriteBit,
                DstAccessMask =
                    VkAccessFlags.VertexAttributeReadBit |
                    VkAccessFlags.IndexReadBit |
                    VkAccessFlags.IndirectCommandReadBit |
                    VkAccessFlags.ShaderReadBit |
                    VkAccessFlags.ShaderWriteBit
            };
            _commandBuffer.PipelineBarrier(
                VkPipelineStageFlags.TransferBit,
                VkPipelineStageFlags.VertexInputBit |
                    VkPipelineStageFlags.DrawIndirectBit |
                    VkPipelineStageFlags.ComputeShaderBit,
                VkDependencyFlags.None,
                [terrainUploadBarrier],
                [],
                []);
        }
        if (terrainUploadsCanRecycle)
        {
            // Poll confirms that previously submitted staging transfers have
            // completed. The batch submitted above targets only newly allocated
            // slices, so it does not prevent recycling retired ranges. Requiring
            // a completely upload-free frame starves reclamation during continuous
            // camera-driven LOD publication and causes the GPU arena to grow.
            long retiredDrainStarted = TerrainDiagnostics.BeginStage();
            DrainRetiredTerrainChunks();
            DrainRetiredGpuDrawGroups();
            TerrainDiagnostics.RecordStage(
                TerrainProfileStage.RetiredBufferDrain,
                retiredDrainStarted);
        }
        WriteGpuTimestamp(frame, GpuTimestampComputeStart, VkPipelineStageFlags.ComputeShaderBit);
        _terrainGpuLodSelector?.Record(
            _commandBuffer, _frameIndex, _recordingFrameSerial);
        _terrainGpuBatchMesher?.RecordNext(
            _commandBuffer, _frameIndex, _recordingFrameSerial);
        _terrainGpuSdfClassifier?.RecordNext(_commandBuffer, _frameIndex);

        if (_terrainGpuDrawCuller is not null && _gpuDrawGroups.Count > 0)
        {
            Span<Vector4> frustumPlanes = stackalloc Vector4[6];
            frustum.CopyPlanes(frustumPlanes);
            _terrainGpuDrawCuller.Record(
                _commandBuffer,
                _gpuDrawGroups,
                frustumPlanes,
                new Vector3(cameraTarget.X, cameraTarget.Y, cameraTarget.Z),
                curvatureCullingExpansion,
                enableCulling: _terrainFrustumCulling && frustum.IsValid);
        }

        // Rebuild the small CPU control-plane page list once, then transfer
        // only changed active masks into each page's indirect firstInstance field.
        // This must happen outside the render pass because vkCmdUpdateBuffer is
        // a transfer command.
        RecordGpuOutputPageMasks();

        WriteGpuTimestamp(frame, GpuTimestampComputeEnd, VkPipelineStageFlags.ComputeShaderBit);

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
                Framebuffer = frame.Framebuffers[imageIndex],
                RenderArea = new VkRect2D(_extent),
                ClearValueCount = 2,
                ClearValues = clearValues
            },
            VkSubpassContents.Inline);

        Span<float> scenePushConstants = stackalloc float[32]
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
                (brushPreview.W > 0f ? 16f : 0f),
            detailBounds.X,
            detailBounds.Y,
            detailBounds.Z,
            detailBounds.W,
            detailYBounds.X,
            detailYBounds.Y,
            environment.RegionFrame.RadiusMeters,
            0f,
            brushPreview.X,
            brushPreview.Y,
            brushPreview.Z,
            brushPreview.W,
            environment.Sun.DirectionToSun.X,
            environment.Sun.DirectionToSun.Y,
            environment.Sun.DirectionToSun.Z,
            environment.Sun.DirectIntensity,
            environment.Sun.Color.X,
            environment.Sun.Color.Y,
            environment.Sun.Color.Z,
            environment.Sun.Daylight
        };

        _commandBuffer.PushConstants(
            _terrainPipelineLayout,
            VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
            0,
            MemoryMarshal.AsBytes(scenePushConstants));

        // Draw the sky using the same world-space sun state used by terrain lighting.
        WriteGpuTimestamp(frame, GpuTimestampSkyStart, VkPipelineStageFlags.BottomOfPipeBit);
        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, _skyPipeline);
        _commandBuffer.Draw(3, 1, 0, 0);
        WriteGpuTimestamp(frame, GpuTimestampSkyEnd, VkPipelineStageFlags.BottomOfPipeBit);

        // The active set is a complete full-world LOD cover. Frustum culling
        // affects draw submission only; it never evicts source or mesh residency.
        scenePushConstants[11] =
            (showHorizontalSlice ? 1f : 0f) +
            (brushPreview.W > 0f ? 16f : 0f);
        _commandBuffer.PushConstants(
            _terrainPipelineLayout,
            VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
            0,
            MemoryMarshal.AsBytes(scenePushConstants));

        // Only active LOD nodes inside the camera frustum submit draw calls.
        // Frustum culling never removes their CPU or GPU residency.
        WriteGpuTimestamp(frame, GpuTimestampTerrainStart, VkPipelineStageFlags.BottomOfPipeBit);
        long terrainCommandsStarted = Stopwatch.GetTimestamp();
        int terrainDrawCalls = 0;
        int visibleTerrainChunks = 0;
        int terrainMaterialRanges = 0;
        Vector3 baseColor = new(terrainColor.X, terrainColor.Y, terrainColor.Z);

        if (_activeGpuChunks.Count > 0)
        {
            _commandBuffer.BindPipeline(
                VkPipelineBindPoint.Graphics,
                _terrainPipeline);

            if (_terrainGpuDrawCuller is not null && _gpuDrawGroups.Count > 0)
            {
                terrainDrawCalls += DrawTerrainGroups(scenePushConstants, baseColor);
                terrainMaterialRanges = _activeTerrainMaterialRangeCount;
                visibleTerrainChunks = _activeGpuChunks.Count;
            }
            else
            {
                foreach (ActiveGpuTerrainChunk active in _activeGpuChunks)
                {
                    GpuChunk chunk = active.Chunk;
                    // GPU regular meshes are submitted by their shared output page
                    // below; this loop is only for the remaining CPU transition mesh.
                    if (chunk.IndexCount == 0)
                        continue;
                    if (_terrainFrustumCulling &&
                        !frustum.Intersects(chunk.BoundsMin, chunk.BoundsMax, curvatureCullingExpansion))
                        continue;

                    terrainMaterialRanges += chunk.DrawRanges.Length;
                    terrainDrawCalls += DrawTerrainChunk(
                        chunk, scenePushConstants, baseColor);
                    visibleTerrainChunks++;
                }
            }

            // Each GPU output page emits one indirect draw. The vertex shader
            // filters inactive page members by their stable mesh id.
            terrainDrawCalls += DrawGpuRegularPages(
                scenePushConstants,
                baseColor);
        }

        double terrainCommandMs =
            Stopwatch.GetElapsedTime(terrainCommandsStarted).TotalMilliseconds;
        TerrainDiagnostics.RecordStage(
            TerrainProfileStage.TerrainCommandRecord,
            terrainCommandsStarted);
        WriteGpuTimestamp(frame, GpuTimestampTerrainEnd, VkPipelineStageFlags.BottomOfPipeBit);
        if (terrainCommandMs >= 2d)
        {
            string visibleMetric =
                _terrainGpuDrawCuller is not null && _gpuDrawGroups.Count > 0
                    ? $"visibleChunks=gpu candidates={_activeGpuChunks.Count}"
                    : $"visibleChunks={visibleTerrainChunks}";
            TerrainDiagnostics.Gpu(
                $"TERRAIN_COMMAND_RECORD draws={terrainDrawCalls} {visibleMetric} " +
                $"materialRanges={terrainMaterialRanges} residentChunks={_terrainChunks.Count} " +
                $"culling={_terrainFrustumCulling} elapsed={terrainCommandMs:0.###}ms");
        }

        WriteGpuTimestamp(frame, GpuTimestampOverlayStart, VkPipelineStageFlags.BottomOfPipeBit);
        TerrainChunkCoord markerCoordinate = TerrainEditMarkerBuilder.ChunkCoordinate;
        if (_terrainChunks.TryGetValue(markerCoordinate, out GpuChunk? markerChunk))
        {
            // Markers are independent overlay geometry. Keep horizontal section.
            _commandBuffer.BindPipeline(
                VkPipelineBindPoint.Graphics,
                _terrainPipeline);
            float terrainFlags = scenePushConstants[11];
            scenePushConstants[11] = showHorizontalSlice ? 1f : 0f;
            _commandBuffer.PushConstants(
                _terrainPipelineLayout,
                VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                0,
                MemoryMarshal.AsBytes(scenePushConstants));
            DrawTerrainChunk(markerChunk, scenePushConstants, baseColor);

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
            // Wireframe shaders use push-constant offset 112; the terrain and
            // sky passes have already consumed the sun color stored at this slot.
            scenePushConstants[28] = wireframeRadius;

            scenePushConstants[11] = baseFlags + 4f;
            _commandBuffer.PushConstants(
                _terrainPipelineLayout,
                VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                0,
                MemoryMarshal.AsBytes(scenePushConstants));
            DrawTerrainWireframeDetails(
                _terrainWireHiddenPipeline, useDetailedSurface,
                frustum, _terrainFrustumCulling, curvatureCullingExpansion,
                wireframeCameraXZ, wireframeChunkRadius);
            DrawGpuRegularWireframeDetails(
                _terrainGpuWireHiddenPipeline,
                useDetailedSurface,
                scenePushConstants,
                frustum,
                _terrainFrustumCulling,
                curvatureCullingExpansion,
                wireframeCameraXZ,
                wireframeChunkRadius);

            scenePushConstants[11] = baseFlags + 12f;
            _commandBuffer.PushConstants(
                _terrainPipelineLayout,
                VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                0,
                MemoryMarshal.AsBytes(scenePushConstants));
            DrawTerrainWireframeDetails(
                _terrainWireVisiblePipeline, useDetailedSurface,
                frustum, _terrainFrustumCulling, curvatureCullingExpansion,
                wireframeCameraXZ, wireframeChunkRadius);
            DrawGpuRegularWireframeDetails(
                _terrainGpuWireVisiblePipeline,
                useDetailedSurface,
                scenePushConstants,
                frustum,
                _terrainFrustumCulling,
                curvatureCullingExpansion,
                wireframeCameraXZ,
                wireframeChunkRadius);
        }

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
