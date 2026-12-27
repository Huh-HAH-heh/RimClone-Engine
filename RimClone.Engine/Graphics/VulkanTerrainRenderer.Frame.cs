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
        float sectionHeightMeters,
        bool showHorizontalSlice,
        bool useDetailedSurface,
        bool showTriangleWireframe,
        bool showHiddenTriangleEdges,
        Vector4 detailBounds,
        Vector2 detailYBounds,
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
        TerrainDiagnostics.RecordStage(
            TerrainProfileStage.FrameFenceWait,
            fenceStarted);

        frame.CompletedSerial = frame.SubmittedSerial;
        ReadGpuTimestampResults(frame);
        _recordingFrameSerial = ++_nextFrameSerial;
        _commandBuffer = frame.CommandBuffer;

        if (_lastReportedTerrainRenderMode != (int)volumeBenchMode)
        {
            _lastReportedTerrainRenderMode = (int)volumeBenchMode;
            bool volumeRoute = volumeBenchMode != TerrainVolumeBenchMode.MainMesh;
            TerrainDiagnostics.Gpu(
                $"TERRAIN_RENDER_ROUTE backend={volumeBenchMode} " +
                $"route={(volumeRoute ? "volume-raymarch" : "legacy-mesh")} " +
                $"legacyMeshDrawCalls={(volumeRoute ? 0 : -1)} " +
                $"legacyResidentChunks={_terrainChunks.Count} " +
                $"legacyRetiredChunks={_retiredTerrainChunks.Count} " +
                $"legacyActiveChunks={_activeTerrainChunks?.Length ?? 0} " +
                $"volumePipelineReady={(volumeBenchMode == TerrainVolumeBenchMode.SparseBrick
                    ? TerrainBenchSparseReady
                    : volumeBenchMode == TerrainVolumeBenchMode.NanoVdb && TerrainBenchNanoReady)}");
        }

        if (volumeBenchMode != TerrainVolumeBenchMode.MainMesh &&
            (_terrainChunks.Count != 0 ||
             _retiredTerrainChunks.Count != 0 ||
             _activeTerrainChunks is not null))
        {
            throw new InvalidOperationException(
                $"Volume backend {volumeBenchMode} rejected stale MainMesh residency: " +
                $"activeChunks={_terrainChunks.Count}, retiredChunks={_retiredTerrainChunks.Count}, " +
                $"activeDrawList={_activeTerrainChunks?.Length ?? 0}. " +
                "ReleaseLegacyTerrainMeshResidency must complete before volume rendering.");
        }

        if (volumeBenchMode == TerrainVolumeBenchMode.MainMesh)
        {
            long retiredDrainStarted = TerrainDiagnostics.BeginStage();
            DrainRetiredTerrainChunks();
            TerrainDiagnostics.RecordStage(
                TerrainProfileStage.RetiredBufferDrain,
                retiredDrainStarted);

            long previewDrainStarted = TerrainDiagnostics.BeginStage();
            DrainFastLodPreviewPreparation();
            TerrainDiagnostics.RecordStage(
                TerrainProfileStage.PreviewQueueDrain,
                previewDrainStarted);
        }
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

        if (volumeBenchMode == TerrainVolumeBenchMode.MainMesh && showTriangleWireframe)
            EnsureTerrainWireBuffers(
                useDetailedSurface, frustum, _terrainFrustumCulling,
                curvatureCullingExpansion);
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
        RecordPendingSparsePageUploads(frame);
        ResetGpuTimestampQueries(frame);
        WriteGpuTimestamp(frame, GpuTimestampFrameStart, VkPipelineStageFlags.TopOfPipeBit);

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

        int mainMeshChunkDraws = 0;
        int mainMeshIndexDrawCalls = 0;
        long mainMeshTriangles = 0;
        int markerIndexDrawCalls = 0;
        int wireframePassCount = 0;
        int volumeFullscreenDraws = 0;

        if (volumeBenchMode == TerrainVolumeBenchMode.MainMesh)
        {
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
        Vector3 baseColor = new(terrainColor.X, terrainColor.Y, terrainColor.Z);

        if (_activeTerrainChunks is TerrainChunkCoord[] activeChunks)
        {
            foreach (TerrainChunkCoord coordinate in activeChunks)
            {
                if (!_terrainChunks.TryGetValue(coordinate, out GpuChunk? chunk) ||
                    (_terrainFrustumCulling && !frustum.Intersects(chunk.BoundsMin, chunk.BoundsMax, curvatureCullingExpansion)))
                    continue;

                int chunkDrawCalls = DrawTerrainChunk(
                    coordinate, scenePushConstants, baseColor);
                terrainDrawCalls += chunkDrawCalls;
                mainMeshIndexDrawCalls += chunkDrawCalls;
                mainMeshChunkDraws++;
                mainMeshTriangles += chunk.TriangleCount;
                visibleTerrainChunks++;
            }
        }
        else
        {
            foreach (KeyValuePair<TerrainChunkCoord, GpuChunk> pair in _terrainChunks)
            {
                TerrainChunkCoord coordinate = pair.Key;
                GpuChunk chunk = pair.Value;
                if (coordinate.X < 0 || coordinate.Y < 0 || coordinate.Z < 0 ||
                    (_terrainFrustumCulling && !frustum.Intersects(chunk.BoundsMin, chunk.BoundsMax, curvatureCullingExpansion)))
                    continue;

                terrainDrawCalls += DrawTerrainChunk(
                    coordinate, scenePushConstants, baseColor);
                visibleTerrainChunks++;
            }
        }

        double terrainCommandMs =
            Stopwatch.GetElapsedTime(terrainCommandsStarted).TotalMilliseconds;
        TerrainDiagnostics.RecordStage(
            TerrainProfileStage.TerrainCommandRecord,
            terrainCommandsStarted);
        WriteGpuTimestamp(frame, GpuTimestampTerrainEnd, VkPipelineStageFlags.BottomOfPipeBit);
        if (terrainCommandMs >= 2d)
        {
            TerrainDiagnostics.Gpu(
                $"TERRAIN_COMMAND_RECORD draws={terrainDrawCalls} " +
                $"visibleChunks={visibleTerrainChunks} residentChunks={_terrainChunks.Count} " +
                $"culling={_terrainFrustumCulling} elapsed={terrainCommandMs:0.###}ms");
        }

        WriteGpuTimestamp(frame, GpuTimestampOverlayStart, VkPipelineStageFlags.BottomOfPipeBit);
        TerrainChunkCoord markerCoordinate = TerrainEditMarkerBuilder.ChunkCoordinate;
        if (_terrainChunks.ContainsKey(markerCoordinate))
        {
            // Markers are independent overlay geometry. Keep horizontal section.
            float terrainFlags = scenePushConstants[11];
            scenePushConstants[11] = showHorizontalSlice ? 1f : 0f;
            _commandBuffer.PushConstants(
                _terrainPipelineLayout,
                VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                0,
                MemoryMarshal.AsBytes(scenePushConstants));
            markerIndexDrawCalls = DrawTerrainChunk(
                markerCoordinate, scenePushConstants, baseColor);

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

            if (showHiddenTriangleEdges)
            {
                wireframePassCount++;
                scenePushConstants[11] = baseFlags + 4f;
                _commandBuffer.PushConstants(
                    _terrainPipelineLayout,
                    VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                    0,
                    MemoryMarshal.AsBytes(scenePushConstants));
                DrawTerrainWireframeDetails(
                    _terrainWireHiddenPipeline, useDetailedSurface,
                    frustum, _terrainFrustumCulling, curvatureCullingExpansion);
            }

            wireframePassCount++;
            scenePushConstants[11] = baseFlags + 12f;
            _commandBuffer.PushConstants(
                _terrainPipelineLayout,
                VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                0,
                MemoryMarshal.AsBytes(scenePushConstants));
            DrawTerrainWireframeDetails(
                _terrainWireVisiblePipeline, useDetailedSurface,
                frustum, _terrainFrustumCulling, curvatureCullingExpansion);
        }

        WriteGpuTimestamp(frame, GpuTimestampOverlayEnd, VkPipelineStageFlags.BottomOfPipeBit);
        }
        else
        {
            WriteGpuTimestamp(frame, GpuTimestampSkyStart, VkPipelineStageFlags.BottomOfPipeBit);
            WriteGpuTimestamp(frame, GpuTimestampSkyEnd, VkPipelineStageFlags.BottomOfPipeBit);
            WriteGpuTimestamp(frame, GpuTimestampOverlayStart, VkPipelineStageFlags.BottomOfPipeBit);

            long volumeStarted = Stopwatch.GetTimestamp();
            WriteGpuTimestamp(frame, GpuTimestampTerrainStart, VkPipelineStageFlags.BottomOfPipeBit);
            bool volumeDrawn = DrawTerrainVolumeBench(
                _commandBuffer,
                volumeBenchMode,
                yaw,
                pitch,
                cameraDistance,
                aspectRatio,
                new Vector3(cameraTarget.X, cameraTarget.Y, cameraTarget.Z),
                sectionHeightMeters,
                showHorizontalSlice,
                showTriangleWireframe,
                showHiddenTriangleEdges,
                brushPreview,
                new Vector3(terrainColor.X, terrainColor.Y, terrainColor.Z),
                new Vector3(backgroundColor.X, backgroundColor.Y, backgroundColor.Z),
                environment.Sun.DirectionToSun,
                environment.Sun.DirectIntensity);
            WriteGpuTimestamp(frame, GpuTimestampTerrainEnd, VkPipelineStageFlags.BottomOfPipeBit);
            TerrainDiagnostics.RecordStage(
                TerrainProfileStage.TerrainCommandRecord,
                volumeStarted);
            if (volumeDrawn)
            {
                volumeFullscreenDraws = 1;
                _lastLoggedVolumeUnavailableMode = int.MinValue;
            }
            else if (_lastLoggedVolumeUnavailableMode != (int)volumeBenchMode)
            {
                _lastLoggedVolumeUnavailableMode = (int)volumeBenchMode;
                TerrainDiagnostics.Gpu($"VOLUME_BENCH_BACKEND_NOT_READY mode={volumeBenchMode}");
            }

            WriteGpuTimestamp(frame, GpuTimestampOverlayEnd, VkPipelineStageFlags.BottomOfPipeBit);
        }

        if ((_recordingFrameSerial % 120) == 1)
        {
            bool volumeRoute = volumeBenchMode != TerrainVolumeBenchMode.MainMesh;
            TerrainDiagnostics.Gpu(
                $"TERRAIN_FRAME_ROUTE serial={_recordingFrameSerial} backend={volumeBenchMode} " +
                $"route={(volumeRoute ? "volume-raymarch" : "legacy-indexed")} " +
                $"volumeFullscreenDraws={volumeFullscreenDraws} " +
                $"mainMeshChunks={mainMeshChunkDraws} mainMeshIndexDrawCalls={mainMeshIndexDrawCalls} " +
                $"mainMeshTriangles={mainMeshTriangles} markerIndexDrawCalls={markerIndexDrawCalls} " +
                $"wireframePasses={wireframePassCount} " +
                $"volumeNormalDebug={showTriangleWireframe} volumeBackfaceDebug={showHiddenTriangleEdges} " +
                $"legacyResidentChunks={_terrainChunks.Count} " +
                $"legacyActiveChunks={_activeTerrainChunks?.Length ?? -1} " +
                $"volumeStorageReady={(volumeBenchMode == TerrainVolumeBenchMode.SparseBrick
                    ? TerrainBenchSparseReady
                    : volumeBenchMode == TerrainVolumeBenchMode.NanoVdb && TerrainBenchNanoReady)}");
        }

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
