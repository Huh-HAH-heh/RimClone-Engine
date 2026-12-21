using System.Diagnostics;
using System.Numerics;

using Brutal;
using Brutal.Memory;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;
using RimClone.Engine.Diagnostics;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.Graphics;

internal sealed unsafe partial class VulkanTerrainRenderer
{
    private const int MaxFastLodPreviewUploadsPerFrame = 8;

    private readonly record struct ActiveGpuTerrainChunk(
        TerrainChunkCoord Coordinate,
        GpuChunk Chunk);

    private readonly List<ActiveGpuTerrainChunk> _activeGpuChunks = new(4096);
    private readonly Dictionary<TerrainChunkCoord, int> _activeGpuChunkIndices = new(4096);
    private readonly HashSet<TerrainChunkCoord> _activeTerrainKeys = new();

    private readonly record struct FastLodPreviewInput(
        TerrainSurfacePacket BasePacket,
        ulong ExpectedVisualHash);

    private readonly record struct FastLodPreviewOutput(
        TerrainSurfacePacket BasePacket,
        ulong ExpectedVisualHash,
        TerrainSurfacePacket VisualPacket);

    private readonly record struct FastLodPreviewBatch(
        long Revision,
        long DrawListGeneration,
        long MeshGeneration,
        FastLodPreviewOutput[] Outputs);

    private TerrainFastLodEdit[] _fastLodEdits = [];
    private long _fastLodEditRevision = -1;
    private long _fastLodPreparedRevision = -1;
    private long _fastLodDrawListGeneration;
    private long _fastLodPreviewOutputDrawListGeneration = -1;
    private long _fastLodMeshGeneration;
    private long _fastLodPreviewOutputMeshGeneration = -1;
    private Task<FastLodPreviewBatch>? _fastLodPreviewTask;
    private FastLodPreviewOutput[]? _fastLodPreviewOutputs;
    private long _fastLodPreviewOutputRevision = -1;
    private int _fastLodPreviewOutputIndex;

    private void RebuildActiveGpuChunks()
    {
        _activeTerrainKeys.Clear();
        _activeGpuChunks.Clear();
        _activeGpuChunkIndices.Clear();

        if (_activeTerrainChunks is TerrainChunkCoord[] activeKeys)
        {
            foreach (TerrainChunkCoord coordinate in activeKeys)
            {
                if (!_activeTerrainKeys.Add(coordinate))
                    continue;

                if (_terrainChunks.TryGetValue(coordinate, out GpuChunk? chunk))
                    AddActiveGpuChunk(coordinate, chunk);
            }

            return;
        }

        foreach ((TerrainChunkCoord coordinate, GpuChunk chunk) in _terrainChunks)
        {
            if (coordinate.X < 0 || coordinate.Y < 0 || coordinate.Z < 0)
                continue;

            _activeTerrainKeys.Add(coordinate);
            AddActiveGpuChunk(coordinate, chunk);
        }
    }

    private void AddActiveGpuChunk(TerrainChunkCoord coordinate, GpuChunk chunk)
    {
        bool isActive = _activeTerrainChunks is null
            ? coordinate.X >= 0 && coordinate.Y >= 0 && coordinate.Z >= 0
            : _activeTerrainKeys.Contains(coordinate);
        if (!isActive)
            return;

        var entry = new ActiveGpuTerrainChunk(coordinate, chunk);
        if (_activeGpuChunkIndices.TryGetValue(coordinate, out int index))
        {
            _activeGpuChunks[index] = entry;
            return;
        }

        _activeGpuChunkIndices.Add(coordinate, _activeGpuChunks.Count);
        _activeGpuChunks.Add(entry);
    }

    private void RemoveActiveGpuChunk(TerrainChunkCoord coordinate)
    {
        if (!_activeGpuChunkIndices.Remove(coordinate, out int index))
            return;

        int lastIndex = _activeGpuChunks.Count - 1;
        if (index != lastIndex)
        {
            ActiveGpuTerrainChunk moved = _activeGpuChunks[lastIndex];
            _activeGpuChunks[index] = moved;
            _activeGpuChunkIndices[moved.Coordinate] = index;
        }

        _activeGpuChunks.RemoveAt(lastIndex);
    }

    public void SetFastLodEdits(TerrainFastLodEdit[] edits, long revision)
    {
        ArgumentNullException.ThrowIfNull(edits);
        if (_fastLodEditRevision == revision)
            return;

        _fastLodEdits = (TerrainFastLodEdit[])edits.Clone();
        _fastLodEditRevision = revision;
        StartFastLodPreviewPreparation();
        TerrainDiagnostics.Gpu(
            $"FAST_LOD_PREVIEW_QUEUED revision={revision} edits={edits.Length}");
    }

    private bool NeedsFastLodPreview(
        GpuChunk chunk,
        TerrainFastLodEdit[] currentEdits)
    {
        // A previous revision may already have changed this visual packet even
        // when its completion batch was only partially published.
        if (chunk.FastLodPreviewRevision >= 0)
            return true;

        foreach (TerrainFastLodEdit edit in currentEdits)
            if (TerrainFastLodDeformer.Intersects(chunk.BasePacket, edit))
                return true;

        return false;
    }

    // Snapshots only affected immutable packets on the render thread. All
    // deformation, index optimization and CPU buffer construction run on a worker.
    private void StartFastLodPreviewPreparation()
    {
        if (_fastLodPreviewTask is not null ||
            _fastLodPreviewOutputs is not null ||
            _fastLodPreparedRevision == _fastLodEditRevision)
            return;

        int capacity = _activeTerrainChunks?.Length ?? _terrainChunks.Count;
        var inputs = new List<FastLodPreviewInput>(Math.Min(capacity, 256));
        if (_activeTerrainChunks is TerrainChunkCoord[] activeChunks)
        {
            foreach (TerrainChunkCoord coordinate in activeChunks)
            {
                if (_terrainChunks.TryGetValue(coordinate, out GpuChunk? chunk) &&
                    NeedsFastLodPreview(chunk, _fastLodEdits))
                    inputs.Add(new FastLodPreviewInput(
                        chunk.BasePacket, chunk.VisualPacket.GeometryHash));
            }
        }
        else
        {
            foreach (GpuChunk chunk in _terrainChunks.Values)
                if (NeedsFastLodPreview(chunk, _fastLodEdits))
                    inputs.Add(new FastLodPreviewInput(
                        chunk.BasePacket, chunk.VisualPacket.GeometryHash));
        }

        long revision = _fastLodEditRevision;
        long drawListGeneration = _fastLodDrawListGeneration;
        long meshGeneration = _fastLodMeshGeneration;
        _fastLodPreparedRevision = revision;
        if (inputs.Count == 0)
            return;

        FastLodPreviewInput[] inputSnapshot = inputs.ToArray();
        TerrainFastLodEdit[] editSnapshot = (TerrainFastLodEdit[])_fastLodEdits.Clone();
        _fastLodPreviewTask = Task.Run(() =>
        {
            var outputs = new List<FastLodPreviewOutput>(inputSnapshot.Length);
            foreach (FastLodPreviewInput input in inputSnapshot)
            {
                long previewStarted = TerrainDiagnostics.BeginStage();
                TerrainSurfacePacket visual = TerrainFastLodDeformer.ApplyAll(
                    input.BasePacket, editSnapshot);
                TerrainDiagnostics.RecordStage(
                    TerrainProfileStage.PreviewDeformation,
                    previewStarted);
                if (visual.GeometryHash == input.ExpectedVisualHash)
                    continue;

                // Only displaced preview geometry is transient. Restoring the
                // committed base packet gets the complete meshoptimizer pipeline.
                bool transientPreview = !ReferenceEquals(visual, input.BasePacket);
                long optimizationStarted = TerrainDiagnostics.BeginStage();
                TerrainGpuMeshData prepared = TerrainGpuMeshAdapter.Build(
                    visual,
                    optimizeOverdraw: !transientPreview,
                    buildMeshlets: !transientPreview);
                TerrainDiagnostics.RecordStage(
                    TerrainProfileStage.MeshOptimization,
                    optimizationStarted);
                visual.PreparedGpuMesh = prepared;
                outputs.Add(new FastLodPreviewOutput(
                    input.BasePacket,
                    input.ExpectedVisualHash,
                    visual));
            }

            return new FastLodPreviewBatch(
                revision, drawListGeneration, meshGeneration, outputs.ToArray());
        });
    }

    // Called after the previous frame fence signals. Vulkan buffer creation and
    // replacement stay on this thread; each frame publishes only a bounded batch.
    private void DrainFastLodPreviewPreparation()
    {
        if (_fastLodPreviewOutputs is not null &&
            (_fastLodPreviewOutputRevision != _fastLodEditRevision ||
             _fastLodPreviewOutputDrawListGeneration != _fastLodDrawListGeneration ||
             _fastLodPreviewOutputMeshGeneration != _fastLodMeshGeneration))
        {
            // Brush edits or active coverage changed while this batch was pending.
            // Drop it instead of publishing stale or incomplete preview coverage.
            _fastLodPreviewOutputs = null;
            _fastLodPreviewOutputIndex = 0;
            _fastLodPreviewOutputRevision = -1;
            _fastLodPreviewOutputDrawListGeneration = -1;
            _fastLodPreviewOutputMeshGeneration = -1;
            _fastLodPreparedRevision = -1;
        }

        if (_fastLodPreviewOutputs is null &&
            _fastLodPreviewTask is Task<FastLodPreviewBatch> task &&
            task.IsCompleted)
        {
            _fastLodPreviewTask = null;
            try
            {
                FastLodPreviewBatch batch = task.GetAwaiter().GetResult();
                if (batch.Revision != _fastLodEditRevision ||
                    batch.DrawListGeneration != _fastLodDrawListGeneration ||
                    batch.MeshGeneration != _fastLodMeshGeneration)
                {
                    _fastLodPreviewOutputs = null;
                    _fastLodPreviewOutputIndex = 0;
                    _fastLodPreviewOutputRevision = -1;
                    _fastLodPreviewOutputDrawListGeneration = -1;
                    _fastLodPreviewOutputMeshGeneration = -1;
                    _fastLodPreparedRevision = -1;
                    StartFastLodPreviewPreparation();
                }
                else
                {
                    _fastLodPreparedRevision = batch.Revision;
                    _fastLodPreviewOutputRevision = batch.Revision;
                    _fastLodPreviewOutputDrawListGeneration = batch.DrawListGeneration;
                    _fastLodPreviewOutputMeshGeneration = batch.MeshGeneration;
                    _fastLodPreviewOutputs = batch.Outputs;
                    _fastLodPreviewOutputIndex = 0;
                    TerrainDiagnostics.Gpu(
                        $"FAST_LOD_PREVIEW_READY revision={batch.Revision} " +
                        $"packets={batch.Outputs.Length}");
                }
            }
            catch (Exception exception)
            {
                TerrainDiagnostics.Gpu(
                    $"FAST_LOD_PREVIEW_ERROR revision={_fastLodPreparedRevision} " +
                    $"type={exception.GetType().Name} message={exception.Message}");
            }
        }

        if (_fastLodPreviewOutputs is FastLodPreviewOutput[] outputs)
        {
            int uploaded = 0;
            while (_fastLodPreviewOutputIndex < outputs.Length &&
                   uploaded < MaxFastLodPreviewUploadsPerFrame)
            {
                FastLodPreviewOutput output = outputs[_fastLodPreviewOutputIndex++];
                if (!_terrainChunks.TryGetValue(
                        output.BasePacket.Chunk, out GpuChunk? current) ||
                    !ReferenceEquals(current.BasePacket, output.BasePacket) ||
                    current.VisualPacket.GeometryHash != output.ExpectedVisualHash)
                    continue;

                UploadTerrainVisual(output.BasePacket, output.VisualPacket, _fastLodPreviewOutputRevision);
                uploaded++;
            }

            if (_fastLodPreviewOutputIndex >= outputs.Length)
            {
                _fastLodPreviewOutputs = null;
                _fastLodPreviewOutputIndex = 0;
                _fastLodPreviewOutputRevision = -1;
                _fastLodPreviewOutputDrawListGeneration = -1;
                _fastLodPreviewOutputMeshGeneration = -1;
                StartFastLodPreviewPreparation();
            }
        }
        else
        {
            StartFastLodPreviewPreparation();
        }
    }

    public void UploadTerrainChunk(TerrainSurfacePacket packet)
    {
        ArgumentNullException.ThrowIfNull(packet);
        // Publish committed SDF geometry first. The active draw list schedules
        // any required temporary deformation on the background preview worker.
        UploadTerrainVisual(packet, packet);
        if (_fastLodEdits.Length > 0 && packet.Chunk.X >= 0)
        {
            // A same-key replacement can change the source mesh without changing
            // the draw-list array. Invalidate preview snapshots of older base packets.
            _fastLodMeshGeneration++;
            _fastLodPreparedRevision = -1;
        }
    }

    private void UploadTerrainVisual(
        TerrainSurfacePacket basePacket,
        TerrainSurfacePacket packet,
        long previewRevision = -1)
    {
        long started = Stopwatch.GetTimestamp();
        bool transientPreview = !ReferenceEquals(basePacket, packet);
        long effectivePreviewRevision = transientPreview ? previewRevision : -1;

        if (_terrainChunks.TryGetValue(packet.Chunk, out GpuChunk? previous) &&
            previous.GeometryHash == packet.GeometryHash)
        {
            basePacket.PreparedGpuMesh = null;
            packet.PreparedGpuMesh = null;
            basePacket.GpuSourceSamples?.Dispose();
            if (!ReferenceEquals(basePacket, packet))
                packet.GpuSourceSamples?.Dispose();
            basePacket.GpuSourceSamples = null;
            packet.GpuSourceSamples = null;
            previous.BasePacket = basePacket;
            previous.VisualPacket = packet;
            previous.FastLodPreviewRevision = effectivePreviewRevision;
            TerrainDiagnostics.Gpu(
                $"UPLOAD_SKIP tile={packet.Chunk} hash={packet.GeometryHash:X16} " +
                $"triangles={packet.TriangleCount} reason=unchanged");
            return;
        }

        TerrainGpuSourceSampleBlock? gpuSamples =
            packet.GpuSourceSamples ?? basePacket.GpuSourceSamples;
        if (!ReferenceEquals(basePacket, packet))
        {
            if (!ReferenceEquals(basePacket.GpuSourceSamples, gpuSamples))
                basePacket.GpuSourceSamples?.Dispose();
            if (!ReferenceEquals(packet.GpuSourceSamples, gpuSamples))
                packet.GpuSourceSamples?.Dispose();
        }
        basePacket.GpuSourceSamples = null;
        packet.GpuSourceSamples = null;
        if (gpuSamples is not null)
        {
            if (_terrainGpuSdfClassifier is not null)
                _terrainGpuSdfClassifier.Enqueue(gpuSamples);
            else
                gpuSamples.Dispose();
        }

        TerrainGpuMeshData mesh;
        if (packet.PreparedGpuMesh is TerrainGpuMeshData prepared)
        {
            mesh = prepared;
        }
        else
        {
            long optimizationStarted = TerrainDiagnostics.BeginStage();
            mesh = TerrainGpuMeshAdapter.Build(
                packet,
                optimizeOverdraw: !transientPreview,
                buildMeshlets: !transientPreview);
            TerrainDiagnostics.RecordStage(
                TerrainProfileStage.MeshOptimization,
                optimizationStarted);
        }
        // The prepared arrays are now consumed by the upload. Do not retain them
        // in the surface packets held by the GPU cache.
        basePacket.PreparedGpuMesh = null;
        packet.PreparedGpuMesh = null;
        double convertMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (mesh.Vertices.Length == 0 || mesh.IndexCount == 0)
        {
            RemoveTerrainChunk(packet.Chunk);
            return;
        }

        long uploadStarted = TerrainDiagnostics.BeginStage();
        ByteSize vertexSize = ByteSize.Of(mesh.Vertices);
        VkResult vertexResult = _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = vertexSize,
                Usage = VkBufferUsageFlags.VertexBufferBit
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags =
                    VmaAllocationCreateFlags.HostAccessSequentialWriteBit |
                    VmaAllocationCreateFlags.MappedBit
            },
            out VkBuffer newBuffer,
            out VmaAllocation newAllocation,
            out VmaAllocationInfo vertexInfo);

        if (vertexResult != VkResult.Success)
            throw new InvalidOperationException($"VMA terrain vertex allocation failed: {vertexResult}.");

        ByteSize indexSize = mesh.Indices16 is not null
            ? ByteSize.Of(mesh.Indices16)
            : ByteSize.Of(mesh.Indices32!);
        VkResult indexResult = _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = indexSize,
                Usage = VkBufferUsageFlags.IndexBufferBit
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags =
                    VmaAllocationCreateFlags.HostAccessSequentialWriteBit |
                    VmaAllocationCreateFlags.MappedBit
            },
            out VkBuffer newIndexBuffer,
            out VmaAllocation newIndexAllocation,
            out VmaAllocationInfo indexInfo);

        if (indexResult != VkResult.Success)
        {
            _allocator.DestroyBuffer(newBuffer, newAllocation);
            throw new InvalidOperationException($"VMA terrain index allocation failed: {indexResult}.");
        }

        mesh.Vertices.AsSpan().CopyTo(
            new Span<TerrainGpuVertex>((void*)vertexInfo.PMappedData, mesh.Vertices.Length));
        if (mesh.Indices16 is ushort[] indices16)
            indices16.AsSpan().CopyTo(
                new Span<ushort>((void*)indexInfo.PMappedData, indices16.Length));
        else
            mesh.Indices32!.AsSpan().CopyTo(
                new Span<uint>((void*)indexInfo.PMappedData, mesh.Indices32.Length));

        _allocator.FlushAllocation(newAllocation, ByteSize.Zero, vertexSize);
        _allocator.FlushAllocation(newIndexAllocation, ByteSize.Zero, indexSize);

        // Replacements are installed immediately. Old buffers are retired after
        // the next frame-fence wait; never insert an extra GPU wait into the render loop.
        if (previous is not null)
            RetireTerrainChunk(previous);

        long newVertexBytes = (long)vertexSize.Bytes;
        long newIndexBytes = (long)indexSize.Bytes;
        var uploadedChunk = new GpuChunk(
            newBuffer,
            newAllocation,
            newIndexBuffer,
            newIndexAllocation,
            mesh.DrawRanges,
            mesh.Meshlets,
            packet.GeometryHash,
            mesh.Vertices.Length,
            newVertexBytes,
            newIndexBytes,
            packet.TriangleCount,
            mesh.Uses16BitIndices,
            mesh.IndexCount,
            mesh.Indices16,
            mesh.Indices32,
            packet,
            basePacket,
            effectivePreviewRevision);
        _terrainChunks[packet.Chunk] = uploadedChunk;
        AddActiveGpuChunk(packet.Chunk, uploadedChunk);

        _gpuVertexCount += mesh.Vertices.Length;
        _gpuTriangleCount += packet.TriangleCount;
        _gpuVertexBytes += newVertexBytes;
        _gpuIndexBytes += newIndexBytes;
        _gpuCpuIndexBytes += mesh.Indices16 is not null
            ? (long)mesh.Indices16.Length * sizeof(ushort)
            : (long)mesh.Indices32!.Length * sizeof(uint);

        TerrainDiagnostics.RecordStage(
            TerrainProfileStage.GpuBufferUpload,
            uploadStarted,
            newVertexBytes + newIndexBytes);

        TerrainDiagnostics.Gpu(
            $"UPLOAD_INDEXED tile={packet.Chunk} hash={packet.GeometryHash:X16} " +
            $"vertices={mesh.Vertices.Length} indices={mesh.IndexCount} indexType={(mesh.Uses16BitIndices ? "u16" : "u32")} " +
            $"triangles={packet.TriangleCount} meshlets={mesh.MeshletCount} " +
            $"vertexBytes={newVertexBytes} indexBytes={newIndexBytes} " +
            $"replaced={previous is not null} meshConversion={convertMs:0.###}ms " +
            $"retiredPending={_retiredTerrainChunks.Count} total={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}ms");
    }

    public void RemoveTerrainChunk(TerrainChunkCoord coordinate)
    {
        Span<TerrainChunkCoord> single = stackalloc TerrainChunkCoord[1];
        single[0] = coordinate;
        RemoveTerrainChunks(single);
    }

    public void RemoveTerrainChunks(ReadOnlySpan<TerrainChunkCoord> coordinates)
    {
        foreach (TerrainChunkCoord coordinate in coordinates)
        {
            if (!_terrainChunks.Remove(coordinate, out GpuChunk? chunk))
                continue;

            RemoveActiveGpuChunk(coordinate);
            RetireTerrainChunk(chunk);
            TerrainDiagnostics.Gpu(
                $"REMOVE_QUEUED tile={coordinate} vertices={chunk.VertexCount} triangles={chunk.TriangleCount}");
        }
    }

    private void RetireTerrainChunk(GpuChunk chunk)
    {
        _retiredTerrainChunks.Enqueue(
            new RetiredTerrainChunk(
                chunk,
                chunk.LastUsedSerial0,
                chunk.LastUsedSerial1));
        if (chunk.HasWireBuffer)
            _gpuIndexBytes -= chunk.WireIndexBytes;
        _gpuVertexCount -= chunk.VertexCount;
        _gpuTriangleCount -= chunk.TriangleCount;
        _gpuVertexBytes -= chunk.VertexBytes;
        _gpuIndexBytes -= chunk.IndexBytes;
        _gpuCpuIndexBytes -= chunk.CpuIndexBytes;
    }

    // A retired mesh is released only after every submitted frame that
    // referenced it has completed on the single graphics queue.
    private void DrainRetiredTerrainChunks(int maxChunks = 16)
    {
        int retired = 0;
        int remaining = _retiredTerrainChunks.Count;
        while (remaining-- > 0 && retired < maxChunks)
        {
            RetiredTerrainChunk item = _retiredTerrainChunks.Dequeue();
            if (_frames[0].CompletedSerial < item.AfterSerial0 ||
                _frames[1].CompletedSerial < item.AfterSerial1)
            {
                _retiredTerrainChunks.Enqueue(item);
                continue;
            }

            GpuChunk chunk = item.Chunk;
            _allocator.DestroyBuffer(chunk.Buffer, chunk.Allocation);
            _allocator.DestroyBuffer(chunk.IndexBuffer, chunk.IndexAllocation);
            if (chunk.HasWireBuffer)
                _allocator.DestroyBuffer(chunk.WireIndexBuffer, chunk.WireIndexAllocation);
            retired++;
        }
    }

    private void EnsureTerrainWireBuffers(
        bool useDetailedSurface,
        in TerrainCameraFrustum frustum,
        bool useFrustumCulling,
        float curvatureCullingExpansionMeters)
    {
        if (!useDetailedSurface)
            return;

        foreach (ActiveGpuTerrainChunk active in _activeGpuChunks)
        {
            GpuChunk chunk = active.Chunk;
            if (useFrustumCulling &&
                !frustum.Intersects(chunk.BoundsMin, chunk.BoundsMax, curvatureCullingExpansionMeters))
                continue;

            EnsureWireBuffer(chunk);
        }
    }

    private void EnsureWireBuffer(GpuChunk chunk)
    {
        if (chunk.HasWireBuffer)
            return;

        TerrainGpuIndexData wire = TerrainGpuMeshAdapter.BuildWireIndices(
            chunk.CpuIndices16, chunk.CpuIndices32);
        chunk.HasWireBuffer = true;
        chunk.WireIndexCount = wire.Count;
        chunk.WireUses16BitIndices = wire.Uses16BitIndices;
        if (wire.Count == 0)
            return;

        ByteSize indexSize = wire.Indices16 is not null
            ? ByteSize.Of(wire.Indices16)
            : ByteSize.Of(wire.Indices32!);
        VkResult result = _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = indexSize,
                Usage = VkBufferUsageFlags.IndexBufferBit
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags =
                    VmaAllocationCreateFlags.HostAccessSequentialWriteBit |
                    VmaAllocationCreateFlags.MappedBit
            },
            out VkBuffer buffer,
            out VmaAllocation allocation,
            out VmaAllocationInfo allocationInfo);

        if (result != VkResult.Success)
        {
            chunk.HasWireBuffer = false;
            chunk.WireIndexCount = 0;
            throw new InvalidOperationException($"VMA terrain wire-index allocation failed: {result}.");
        }

        if (wire.Indices16 is ushort[] indices16)
            indices16.AsSpan().CopyTo(
                new Span<ushort>((void*)allocationInfo.PMappedData, indices16.Length));
        else
            wire.Indices32!.AsSpan().CopyTo(
                new Span<uint>((void*)allocationInfo.PMappedData, wire.Indices32.Length));

        _allocator.FlushAllocation(allocation, ByteSize.Zero, indexSize);
        chunk.WireIndexBuffer = buffer;
        chunk.WireIndexAllocation = allocation;
        chunk.WireIndexBytes = (long)indexSize.Bytes;
        _gpuIndexBytes += chunk.WireIndexBytes;
    }

    private void DrawTerrainWireframeDetails(
        VkPipeline pipeline,
        bool useDetailedSurface,
        in TerrainCameraFrustum frustum,
        bool useFrustumCulling,
        float curvatureCullingExpansionMeters)
    {
        if (!useDetailedSurface)
            return;

        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, pipeline);

        foreach (ActiveGpuTerrainChunk active in _activeGpuChunks)
        {
            GpuChunk chunk = active.Chunk;
            if (useFrustumCulling &&
                !frustum.Intersects(chunk.BoundsMin, chunk.BoundsMax, curvatureCullingExpansionMeters))
                continue;

            DrawWireChunk(chunk);
        }
    }

    private void DrawWireChunk(GpuChunk chunk)
    {
        if (!chunk.HasWireBuffer || chunk.WireIndexCount == 0)
            return;

        chunk.MarkUsed(_frameIndex, _recordingFrameSerial);
        _commandBuffer.BindVertexBuffers(
            0,
            [chunk.Buffer],
            [new ByteSize64(0)]);
        _commandBuffer.BindIndexBuffer(
            chunk.WireIndexBuffer,
            ByteSize.Zero,
            chunk.WireUses16BitIndices ? VkIndexType.UInt16 : VkIndexType.UInt32);
        _commandBuffer.DrawIndexed(
            chunk.WireIndexCount,
            instanceCount: 1,
            firstIndex: 0,
            vertexOffset: 0,
            firstInstance: 0);
    }

    private int DrawTerrainChunk(
        GpuChunk chunk,
        Span<float> scenePushConstants,
        System.Numerics.Vector3 baseColor)
    {
        chunk.MarkUsed(_frameIndex, _recordingFrameSerial);
        _commandBuffer.BindVertexBuffers(
            0,
            [chunk.Buffer],
            [new ByteSize64(0)]);
        _commandBuffer.BindIndexBuffer(
            chunk.IndexBuffer,
            ByteSize.Zero,
            chunk.Uses16BitIndices ? VkIndexType.UInt16 : VkIndexType.UInt32);

        int drawCalls = 0;
        foreach (TerrainDrawRange range in chunk.DrawRanges)
        {
            Brutal.Numerics.float3 material =
                TerrainGpuMeshAdapter.GetMaterialColor(range.MaterialId);
            scenePushConstants[8] = baseColor.X * material.X;
            scenePushConstants[9] = baseColor.Y * material.Y;
            scenePushConstants[10] = baseColor.Z * material.Z;
            _commandBuffer.PushConstants(
                _terrainPipelineLayout,
                VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                0,
                System.Runtime.InteropServices.MemoryMarshal.AsBytes(scenePushConstants));

            _commandBuffer.DrawIndexed(
                range.IndexCount,
                instanceCount: 1,
                firstIndex: range.FirstIndex,
                vertexOffset: 0,
                firstInstance: 0);
            drawCalls++;
        }

        return drawCalls;
    }

    private readonly record struct RetiredTerrainChunk(
        GpuChunk Chunk,
        long AfterSerial0,
        long AfterSerial1);

    private sealed class GpuChunk
    {
        public TerrainSurfacePacket BasePacket { get; set; }
        public TerrainSurfacePacket VisualPacket { get; set; }
        public long FastLodPreviewRevision { get; set; }
        public VkBuffer Buffer { get; }
        public VmaAllocation Allocation { get; }
        public VkBuffer IndexBuffer { get; }
        public VmaAllocation IndexAllocation { get; }
        public TerrainDrawRange[] DrawRanges { get; }
        public TerrainMeshletBounds[] Meshlets { get; }
        public ulong GeometryHash { get; }
        public int VertexCount { get; }
        public long VertexBytes { get; }
        public long IndexBytes { get; }
        public int TriangleCount { get; }
        public Vector3 BoundsMin { get; }
        public Vector3 BoundsMax { get; }

        public VkBuffer WireIndexBuffer { get; set; }
        public VmaAllocation WireIndexAllocation { get; set; }
        public bool HasWireBuffer { get; set; }
        public bool WireUses16BitIndices { get; set; }
        public int WireIndexCount { get; set; }
        public long WireIndexBytes { get; set; }
        public bool Uses16BitIndices { get; }
        public int IndexCount { get; }
        public ushort[]? CpuIndices16 { get; }
        public uint[]? CpuIndices32 { get; }
        public long CpuIndexBytes { get; }
        public long LastUsedSerial0 { get; private set; }
        public long LastUsedSerial1 { get; private set; }

        public void MarkUsed(int frameIndex, long serial)
        {
            if (frameIndex == 0)
                LastUsedSerial0 = serial;
            else
                LastUsedSerial1 = serial;
        }

        public GpuChunk(
            VkBuffer buffer,
            VmaAllocation allocation,
            VkBuffer indexBuffer,
            VmaAllocation indexAllocation,
            TerrainDrawRange[] drawRanges,
            TerrainMeshletBounds[] meshlets,
            ulong geometryHash,
            int vertexCount,
            long vertexBytes,
            long indexBytes,
            int triangleCount,
            bool uses16BitIndices,
            int indexCount,
            ushort[]? cpuIndices16,
            uint[]? cpuIndices32,
            TerrainSurfacePacket packet,
            TerrainSurfacePacket basePacket,
            long previewRevision)
        {
            BasePacket = basePacket;
            VisualPacket = packet;
            FastLodPreviewRevision = previewRevision;
            Buffer = buffer;
            Allocation = allocation;
            IndexBuffer = indexBuffer;
            IndexAllocation = indexAllocation;
            DrawRanges = drawRanges;
            Meshlets = meshlets;
            GeometryHash = geometryHash;
            VertexCount = vertexCount;
            VertexBytes = vertexBytes;
            IndexBytes = indexBytes;
            TriangleCount = triangleCount;
            Uses16BitIndices = uses16BitIndices;
            IndexCount = indexCount;
            CpuIndices16 = cpuIndices16;
            CpuIndices32 = cpuIndices32;
            CpuIndexBytes = cpuIndices16 is not null
                ? (long)cpuIndices16.Length * sizeof(ushort)
                : (long)(cpuIndices32?.Length ?? 0) * sizeof(uint);

            if (packet.Positions.Length == 0)
            {
                BoundsMin = Vector3.Zero;
                BoundsMax = Vector3.Zero;
            }
            else
            {
                Vector3 minimum = packet.Positions[0];
                Vector3 maximum = minimum;
                for (int i = 1; i < packet.Positions.Length; i++)
                {
                    minimum = Vector3.Min(minimum, packet.Positions[i]);
                    maximum = Vector3.Max(maximum, packet.Positions[i]);
                }

                BoundsMin = minimum;
                BoundsMax = maximum;
            }
        }
    }
}
