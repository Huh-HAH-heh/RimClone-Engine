using System.Buffers;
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
    private static readonly TerrainGpuMeshData EmptyGpuMeshData = new(
        Array.Empty<TerrainGpuVertex>(),
        Array.Empty<ushort>(),
        null,
        Array.Empty<TerrainDrawRange>(),
        Array.Empty<TerrainMeshletBounds>(),
        0UL);

    private readonly record struct ActiveGpuTerrainChunk(
        TerrainChunkCoord Coordinate,
        GpuChunk Chunk);

    private readonly record struct ActiveGpuOutputPage(
        TerrainGpuOutputPage Page,
        uint MeshMask,
        Vector3 BoundsMin,
        Vector3 BoundsMax);

    private readonly List<ActiveGpuTerrainChunk> _activeGpuChunks = new(4096);
    private readonly Dictionary<TerrainChunkCoord, int> _activeGpuChunkIndices = new(4096);
    private readonly List<ActiveGpuOutputPage> _activeGpuOutputPages = new(512);
    private readonly Dictionary<TerrainGpuOutputPage, int> _activeGpuOutputPageIndices = new(512);
    private bool _gpuOutputPagesDirty = true;
    private int _activeTerrainMaterialRangeCount;
    private readonly Dictionary<TerrainChunkCoord, GpuChunk> _pendingTerrainChunkReplacements = new();
    private readonly List<TerrainChunkCoord> _terrainReplacementKeys = new(256);
    private readonly HashSet<TerrainChunkCoord> _activeTerrainKeys = new();
    private readonly HashSet<TerrainChunkCoord> _pendingTerrainRemovals = new();
    private readonly HashSet<TerrainChunkCoord> _requestedTerrainKeys = new();

    private readonly record struct GpuDrawGroupKey(
        TerrainGpuBufferArena.Segment VertexSegment,
        TerrainGpuBufferArena.Segment IndexSegment,
        bool Uses16BitIndices);

    private readonly record struct RetiredGpuDrawGroup(
        TerrainGpuDrawCuller.DrawGroup Group,
        long AfterSerial0,
        long AfterSerial1);

    private readonly List<TerrainGpuDrawCuller.DrawGroup> _gpuDrawGroups = new(8);
    private readonly Queue<RetiredGpuDrawGroup> _retiredGpuDrawGroups = new();
    private bool _gpuDrawGroupsDirty = true;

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
        _gpuDrawGroupsDirty = true;
        _gpuOutputPagesDirty = true;
        _activeTerrainKeys.Clear();
        _activeGpuChunks.Clear();
        _activeGpuChunkIndices.Clear();
        _activeTerrainMaterialRangeCount = 0;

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

        _gpuOutputPagesDirty = true;
        var entry = new ActiveGpuTerrainChunk(coordinate, chunk);
        if (_activeGpuChunkIndices.TryGetValue(coordinate, out int index))
        {
            _activeTerrainMaterialRangeCount -= _activeGpuChunks[index].Chunk.DrawRanges.Length;
            _activeTerrainMaterialRangeCount += chunk.DrawRanges.Length;
            _activeGpuChunks[index] = entry;
            return;
        }

        _activeGpuChunkIndices.Add(coordinate, _activeGpuChunks.Count);
        _activeGpuChunks.Add(entry);
        _activeTerrainMaterialRangeCount += chunk.DrawRanges.Length;
    }

    private void RemoveActiveGpuChunk(TerrainChunkCoord coordinate)
    {
        _gpuOutputPagesDirty = true;
        if (!_activeGpuChunkIndices.Remove(coordinate, out int index))
            return;

        _activeTerrainMaterialRangeCount -= _activeGpuChunks[index].Chunk.DrawRanges.Length;
        int lastIndex = _activeGpuChunks.Count - 1;
        if (index != lastIndex)
        {
            ActiveGpuTerrainChunk moved = _activeGpuChunks[lastIndex];
            _activeGpuChunks[index] = moved;
            _activeGpuChunkIndices[moved.Coordinate] = index;
        }

        _activeGpuChunks.RemoveAt(lastIndex);
    }

    private void RebuildActiveGpuOutputPages()
    {
        _activeGpuOutputPages.Clear();
        _activeGpuOutputPageIndices.Clear();

        foreach (ActiveGpuTerrainChunk active in _activeGpuChunks)
        {
            GpuChunk chunk = active.Chunk;
            TerrainGpuRegularMesh? mesh = chunk.GpuRegularMesh;
            if (mesh is null || !mesh.IsReady || mesh.IsReleased || mesh.IsRetired ||
                (uint)mesh.PageMeshIndex >= TerrainGpuBatchMesher.MaximumMeshesPerOutputPage)
                continue;

            TerrainGpuOutputPage page = mesh.OutputPage;
            if (page.UsedVertices == 0)
                continue;

            uint meshBit = 1u << mesh.PageMeshIndex;
            if (_activeGpuOutputPageIndices.TryGetValue(page, out int pageIndex))
            {
                ActiveGpuOutputPage current = _activeGpuOutputPages[pageIndex];
                _activeGpuOutputPages[pageIndex] = current with
                {
                    MeshMask = current.MeshMask | meshBit,
                    BoundsMin = Vector3.Min(current.BoundsMin, chunk.BoundsMin),
                    BoundsMax = Vector3.Max(current.BoundsMax, chunk.BoundsMax)
                };
            }
            else
            {
                _activeGpuOutputPageIndices.Add(page, _activeGpuOutputPages.Count);
                _activeGpuOutputPages.Add(new ActiveGpuOutputPage(
                    page,
                    meshBit,
                    chunk.BoundsMin,
                    chunk.BoundsMax));
            }
        }

        _gpuOutputPagesDirty = false;
        TerrainDiagnostics.Gpu(
            $"GPU_OUTPUT_DRAW_PAGES pages={_activeGpuOutputPages.Count} " +
            $"activeChunks={_activeGpuChunks.Count}");
    }

    private void RebuildGpuDrawGroups()
    {
        if (!_gpuDrawGroupsDirty)
            return;

        _gpuDrawGroupsDirty = false;
        if (_gpuDrawGroups.Count > 0)
        {
            foreach (TerrainGpuDrawCuller.DrawGroup oldGroup in _gpuDrawGroups)
            {
                _retiredGpuDrawGroups.Enqueue(new RetiredGpuDrawGroup(
                    oldGroup,
                    oldGroup.LastUsedSerial0,
                    oldGroup.LastUsedSerial1));
            }
            _gpuDrawGroups.Clear();
        }

        foreach (ActiveGpuTerrainChunk active in _activeGpuChunks)
            active.Chunk.DrawGroup = null;

        TerrainGpuDrawCuller? culler = _terrainGpuDrawCuller;
        if (culler is null || _activeGpuChunks.Count == 0)
            return;

        var grouped = new Dictionary<GpuDrawGroupKey, List<GpuChunk>>();
        foreach (ActiveGpuTerrainChunk active in _activeGpuChunks)
        {
            GpuChunk chunk = active.Chunk;
            if (chunk.IndexCount <= 0 ||
                chunk.VertexSlice.Segment is null ||
                chunk.IndexSlice.Segment is null)
                continue;

            var key = new GpuDrawGroupKey(
                chunk.VertexSlice.Segment,
                chunk.IndexSlice.Segment,
                chunk.Uses16BitIndices);
            if (!grouped.TryGetValue(key, out List<GpuChunk>? chunks))
            {
                chunks = new List<GpuChunk>(128);
                grouped.Add(key, chunks);
            }
            chunks.Add(chunk);
        }

        try
        {
            foreach ((GpuDrawGroupKey key, List<GpuChunk> chunks) in grouped)
            {
                int stride = key.Uses16BitIndices ? sizeof(ushort) : sizeof(uint);
                for (int start = 0; start < chunks.Count; start += culler.MaxDrawCount)
                {
                    int count = Math.Min(culler.MaxDrawCount, chunks.Count - start);
                    TerrainGpuDrawItem[] items =
                        ArrayPool<TerrainGpuDrawItem>.Shared.Rent(count);
                    try
                    {
                        for (int i = 0; i < count; i++)
                        {
                            GpuChunk chunk = chunks[start + i];
                            uint firstIndex = checked((uint)(
                                (ulong)chunk.IndexSlice.Offset.Bytes / (uint)stride));
                            int vertexOffset = checked((int)(
                                (ulong)chunk.VertexSlice.Offset.Bytes /
                                (uint)System.Runtime.CompilerServices.Unsafe.SizeOf<TerrainGpuVertex>()));

                            items[i] = new TerrainGpuDrawItem(
                                chunk.BoundsMin,
                                chunk.BoundsMax,
                                checked((uint)chunk.IndexCount),
                                firstIndex,
                                vertexOffset);
                        }

                        TerrainGpuDrawCuller.DrawGroup group = culler.CreateGroup(
                            key.VertexSegment,
                            key.IndexSegment,
                            key.Uses16BitIndices,
                            items.AsSpan(0, count));
                        _gpuDrawGroups.Add(group);
                        for (int i = 0; i < count; i++)
                            chunks[start + i].DrawGroup = group;
                    }
                    finally
                    {
                        ArrayPool<TerrainGpuDrawItem>.Shared.Return(items, clearArray: false);
                    }
                }
            }
        }
        catch
        {
            foreach (TerrainGpuDrawCuller.DrawGroup group in _gpuDrawGroups)
                culler.ReleaseGroup(group);
            _gpuDrawGroups.Clear();
            _gpuDrawGroupsDirty = true;
            throw;
        }

        TerrainDiagnostics.Gpu(
            $"GPU_DRAW_GROUPS rebuilt groups={_gpuDrawGroups.Count} chunks={_activeGpuChunks.Count}");
    }

    public bool TryDequeueGpuTerrainFailure(
        out TerrainLodNodeKey node,
        out byte transitionMask)
    {
        TerrainGpuBatchMesher? mesher = _terrainGpuBatchMesher;
        if (mesher is not null &&
            mesher.TryDequeueFailure(out node, out transitionMask))
            return true;

        node = default;
        transitionMask = 0;
        return false;
    }

    private void DrainRetiredGpuDrawGroups()
    {
        TerrainGpuDrawCuller? culler = _terrainGpuDrawCuller;
        if (culler is null)
        {
            _retiredGpuDrawGroups.Clear();
            return;
        }

        int remaining = _retiredGpuDrawGroups.Count;
        while (remaining-- > 0)
        {
            RetiredGpuDrawGroup item = _retiredGpuDrawGroups.Dequeue();
            if (_frames[0].CompletedSerial < item.AfterSerial0 ||
                _frames[1].CompletedSerial < item.AfterSerial1)
            {
                _retiredGpuDrawGroups.Enqueue(item);
                continue;
            }

            culler.ReleaseGroup(item.Group);
        }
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
            if (_pendingTerrainChunkReplacements.Remove(
                    packet.Chunk, out GpuChunk? stalePending))
                RetireTerrainChunk(stalePending);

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

        if (_pendingTerrainChunkReplacements.TryGetValue(
                packet.Chunk, out GpuChunk? pendingPrevious) &&
            pendingPrevious.GeometryHash == packet.GeometryHash)
        {
            basePacket.PreparedGpuMesh = null;
            packet.PreparedGpuMesh = null;
            basePacket.GpuSourceSamples?.Dispose();
            if (!ReferenceEquals(basePacket, packet))
                packet.GpuSourceSamples?.Dispose();
            basePacket.GpuSourceSamples = null;
            packet.GpuSourceSamples = null;
            pendingPrevious.BasePacket = basePacket;
            pendingPrevious.VisualPacket = packet;
            pendingPrevious.FastLodPreviewRevision = effectivePreviewRevision;
            TerrainDiagnostics.Gpu(
                $"UPLOAD_SKIP tile={packet.Chunk} hash={packet.GeometryHash:X16} " +
                "triangles=pending-gpu reason=unchanged");
            return;
        }

        if (_pendingTerrainChunkReplacements.Remove(
                packet.Chunk, out GpuChunk? supersededPending))
            RetireTerrainChunk(supersededPending);

        TerrainGpuSourceSampleBlock? gpuSamples =
            packet.GpuSourceSamples ?? basePacket.GpuSourceSamples;
        TerrainGpuRegularMesh? gpuRegularMesh = null;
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
            if (_terrainGpuBatchMesher is not null)
                gpuRegularMesh = _terrainGpuBatchMesher.Enqueue(gpuSamples);
            else if (_terrainGpuSdfClassifier is not null)
                _terrainGpuSdfClassifier.Enqueue(gpuSamples);
            else
                gpuSamples.Dispose();
        }

        TerrainGpuMeshData mesh;
        if (packet.PreparedGpuMesh is TerrainGpuMeshData prepared)
        {
            mesh = prepared;
        }
        else if (gpuRegularMesh is not null && packet.TriangleCount == 0)
        {
            // GPU owns all topology for this node. Its packet is intentionally
            // empty; do not launch the CPU mesh adapter or meshoptimizer.
            mesh = EmptyGpuMeshData;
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
        bool hasCpuMesh = mesh.Vertices.Length > 0 && mesh.IndexCount > 0;
        if (!hasCpuMesh && gpuRegularMesh is null)
        {
            RemoveTerrainChunk(packet.Chunk);
            return;
        }

        long uploadStarted = TerrainDiagnostics.BeginStage();
        TerrainGpuBufferArena.BufferSlice vertexSlice = default;
        TerrainGpuBufferArena.BufferSlice indexSlice = default;
        if (hasCpuMesh)
        {
            TerrainGpuBufferArena.ChunkAllocation gpuAllocation =
                _terrainGpuBufferArena.Upload(mesh);
            vertexSlice = gpuAllocation.Vertex;
            indexSlice = gpuAllocation.Index;
        }

        // A GPU replacement is staged while the previous complete mesh remains
        // active. The page-level GPU transaction activates the new generation
        // only after all output ranges and indirect arguments are valid.
        long newVertexBytes = (long)vertexSlice.DataSize.Bytes;
        long newIndexBytes = (long)indexSlice.DataSize.Bytes;
        var uploadedChunk = new GpuChunk(
            vertexSlice,
            indexSlice,
            mesh.DrawRanges,
            mesh.Meshlets,
            packet.GeometryHash,
            mesh.Vertices.Length,
            (long)vertexSlice.DataSize.Bytes,
            newIndexBytes,
            packet.TriangleCount,
            mesh.Uses16BitIndices,
            mesh.IndexCount,
            mesh.Indices16,
            mesh.Indices32,
            packet,
            basePacket,
            effectivePreviewRevision,
            gpuRegularMesh);

        bool waitForGpu = gpuRegularMesh is { IsReady: false, IsReleased: false };
        if (waitForGpu)
        {
            _pendingTerrainChunkReplacements[packet.Chunk] = uploadedChunk;
        }
        else
        {
            if (previous is not null)
                RetireTerrainChunk(previous);
            _terrainChunks[packet.Chunk] = uploadedChunk;
            AddActiveGpuChunk(packet.Chunk, uploadedChunk);
            _gpuDrawGroupsDirty = true;
        }

        _gpuVertexCount += mesh.Vertices.Length + (gpuRegularMesh?.VertexCapacity ?? 0);
        _gpuTriangleCount += packet.TriangleCount + (gpuRegularMesh?.TriangleCount ?? 0);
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
            $"triangles={packet.TriangleCount} materialRanges={mesh.DrawRanges.Length} " +
            $"meshlets={mesh.MeshletCount} " +
            $"gpuRegularCapacity={(gpuRegularMesh?.VertexCapacity ?? 0)} " +
            $"vertexBytes={newVertexBytes} indexBytes={newIndexBytes} " +
            $"replaced={previous is not null} meshConversion={convertMs:0.###}ms " +
            $"arenaSegments={_terrainGpuBufferArena.SegmentCount} " +
            $"arenaReserved={_terrainGpuBufferArena.ReservedBytes} arenaFree={_terrainGpuBufferArena.FreeBytes} " +
            $"arenaPartitions={_terrainGpuBufferArena.LivePartitions} " +
            $"retiredPending={_retiredTerrainChunks.Count} total={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}ms");
    }

    private void ActivateReadyTerrainChunkReplacements()
    {
        _terrainReplacementKeys.Clear();
        foreach ((TerrainChunkCoord coordinate, GpuChunk pending) in _pendingTerrainChunkReplacements)
        {
            TerrainGpuRegularMesh? mesh = pending.GpuRegularMesh;
            if (mesh is null || mesh.IsReady || mesh.IsReleased)
                _terrainReplacementKeys.Add(coordinate);
        }

        bool changed = false;
        foreach (TerrainChunkCoord coordinate in _terrainReplacementKeys)
        {
            if (!_pendingTerrainChunkReplacements.Remove(
                    coordinate, out GpuChunk? replacement))
                continue;

            TerrainGpuRegularMesh? mesh = replacement.GpuRegularMesh;
            if (_pendingTerrainRemovals.Contains(coordinate))
            {
                // Do not publish a generation whose removal is already staged.
                RetireTerrainChunk(replacement);
                continue;
            }

            if (mesh is { IsReleased: true } or { IsRetired: true })
            {
                // Failed output pages never replace the last complete generation.
                RetireTerrainChunk(replacement);
                continue;
            }

            if (mesh is not null && !mesh.IsReady)
            {
                _pendingTerrainChunkReplacements[coordinate] = replacement;
                continue;
            }

            if (_terrainChunks.TryGetValue(coordinate, out GpuChunk? previous))
                RetireTerrainChunk(previous);

            _terrainChunks[coordinate] = replacement;
            AddActiveGpuChunk(coordinate, replacement);
            changed = true;
            TerrainDiagnostics.Gpu(
                $"GPU_TERRAIN_GENERATION_ACTIVATED tile={coordinate} " +
                $"hash={replacement.GeometryHash:X16} " +
                $"pageReady={(mesh?.IsReady ?? true)}");
        }

        if (!changed)
            return;

        _gpuDrawGroupsDirty = true;
        _fastLodMeshGeneration++;
        _fastLodPreparedRevision = -1;
        RebuildGpuDrawGroups();
    }

    public void RemoveTerrainChunk(TerrainChunkCoord coordinate)
    {
        Span<TerrainChunkCoord> single = stackalloc TerrainChunkCoord[1];
        single[0] = coordinate;
        RemoveTerrainChunks(single);
    }

    public void RemoveTerrainChunks(ReadOnlySpan<TerrainChunkCoord> coordinates)
    {
        if (_activeTerrainChunks is not null)
        {
            foreach (TerrainChunkCoord coordinate in coordinates)
                if (_terrainChunks.ContainsKey(coordinate) ||
                    _pendingTerrainChunkReplacements.ContainsKey(coordinate))
                    _pendingTerrainRemovals.Add(coordinate);
            return;
        }

        foreach (TerrainChunkCoord coordinate in coordinates)
            RemoveTerrainChunkImmediate(coordinate);
    }

    private void RemoveTerrainChunkImmediate(TerrainChunkCoord coordinate)
    {
        bool removed = false;
        if (_pendingTerrainChunkReplacements.Remove(
                coordinate, out GpuChunk? pending))
        {
            RetireTerrainChunk(pending);
            removed = true;
        }

        if (_terrainChunks.Remove(coordinate, out GpuChunk? chunk))
        {
            RemoveActiveGpuChunk(coordinate);
            RetireTerrainChunk(chunk);
            removed = true;
            TerrainDiagnostics.Gpu(
                $"REMOVE_QUEUED tile={coordinate} vertices={chunk.VertexCount} triangles={chunk.TriangleCount}");
        }

        if (removed)
            _gpuDrawGroupsDirty = true;
    }

    private void RetireTerrainChunk(GpuChunk chunk)
    {
        bool outputPageBecameUnused = chunk.GpuRegularMesh?.Retire() ?? false;
        _retiredTerrainChunks.Enqueue(
            new RetiredTerrainChunk(
                chunk,
                Math.Max(
                    Math.Max(
                        Math.Max(chunk.LastUsedSerial0, chunk.GpuRegularMesh?.LastUsedSerial0 ?? 0),
                        chunk.GpuRegularMesh?.OutputPage.LastUsedSerial0 ?? 0),
                    chunk.DrawGroup?.LastUsedSerial0 ?? 0),
                Math.Max(
                    Math.Max(
                        Math.Max(chunk.LastUsedSerial1, chunk.GpuRegularMesh?.LastUsedSerial1 ?? 0),
                        chunk.GpuRegularMesh?.OutputPage.LastUsedSerial1 ?? 0),
                    chunk.DrawGroup?.LastUsedSerial1 ?? 0)));
        if (chunk.HasWireBuffer)
            _gpuIndexBytes -= chunk.WireIndexBytes;
        _gpuVertexCount -= chunk.VertexCount;
        _gpuTriangleCount -= chunk.TriangleCount;
        _gpuVertexBytes -= chunk.VertexBytes;
        if (outputPageBecameUnused && chunk.GpuRegularMesh is TerrainGpuRegularMesh regularMesh)
        {
            TerrainGpuOutputPage outputPage = regularMesh.OutputPage;
            _gpuVertexCount -= outputPage.UsedVertices;
            _gpuTriangleCount -= checked((int)(outputPage.UsedVertices / 3u));
            _gpuVertexBytes -= outputPage.UsedBytes;
        }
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
            GpuChunk chunk = item.Chunk;

            // A requested LOD draw list can be held while a deferred GPU mesh
            // finishes. During that hold, the old resident chunk/draw group may
            // still be submitted again, so retirement fences must follow live
            // last-use serials instead of only the snapshot taken at retirement.
            long afterSerial0 = Math.Max(
                item.AfterSerial0,
                Math.Max(
                    chunk.LastUsedSerial0,
                    Math.Max(
                        Math.Max(
                            chunk.GpuRegularMesh?.LastUsedSerial0 ?? 0,
                            chunk.GpuRegularMesh?.OutputPage.LastUsedSerial0 ?? 0),
                        chunk.DrawGroup?.LastUsedSerial0 ?? 0)));
            long afterSerial1 = Math.Max(
                item.AfterSerial1,
                Math.Max(
                    chunk.LastUsedSerial1,
                    Math.Max(
                        Math.Max(
                            chunk.GpuRegularMesh?.LastUsedSerial1 ?? 0,
                            chunk.GpuRegularMesh?.OutputPage.LastUsedSerial1 ?? 0),
                        chunk.DrawGroup?.LastUsedSerial1 ?? 0)));

            if (_frames[0].CompletedSerial < afterSerial0 ||
                _frames[1].CompletedSerial < afterSerial1)
            {
                _retiredTerrainChunks.Enqueue(item);
                continue;
            }
            _terrainGpuBufferArena.Free(chunk.VertexSlice);
            _terrainGpuBufferArena.Free(chunk.IndexSlice);
            if (chunk.WireSlice is TerrainGpuBufferArena.BufferSlice wireSlice)
                _terrainGpuBufferArena.Free(wireSlice);
            chunk.GpuRegularMesh?.ReleaseAll();
            retired++;
        }
    }

    private static bool IntersectsHorizontalRadius(
        Vector3 boundsMin,
        Vector3 boundsMax,
        in Vector2 center,
        float radius)
    {
        float dx = center.X < boundsMin.X
            ? boundsMin.X - center.X
            : center.X > boundsMax.X
                ? center.X - boundsMax.X
                : 0f;
        float dz = center.Y < boundsMin.Z
            ? boundsMin.Z - center.Y
            : center.Y > boundsMax.Z
                ? center.Y - boundsMax.Z
                : 0f;
        return dx * dx + dz * dz <= radius * radius;
    }

    private static bool IntersectsHorizontalRadius(
        GpuChunk chunk,
        in Vector2 center,
        float radius)
    {
        float dx = center.X < chunk.BoundsMin.X
            ? chunk.BoundsMin.X - center.X
            : center.X > chunk.BoundsMax.X
                ? center.X - chunk.BoundsMax.X
                : 0f;
        float dz = center.Y < chunk.BoundsMin.Z
            ? chunk.BoundsMin.Z - center.Y
            : center.Y > chunk.BoundsMax.Z
                ? center.Y - chunk.BoundsMax.Z
                : 0f;
        return dx * dx + dz * dz <= radius * radius;
    }

    private void EnsureTerrainWireBuffers(
        bool useDetailedSurface,
        in TerrainCameraFrustum frustum,
        bool useFrustumCulling,
        float curvatureCullingExpansionMeters,
        in Vector2 cameraPositionXZ,
        float wireframeRadiusMeters)
    {
        if (!useDetailedSurface)
            return;

        foreach (ActiveGpuTerrainChunk active in _activeGpuChunks)
        {
            GpuChunk chunk = active.Chunk;
            if (!IntersectsHorizontalRadius(chunk, cameraPositionXZ, wireframeRadiusMeters) ||
                (useFrustumCulling &&
                 !frustum.Intersects(
                     chunk.BoundsMin, chunk.BoundsMax,
                     curvatureCullingExpansionMeters)))
                continue;

            EnsureWireBuffer(chunk);
        }
    }

    private void EnsureWireBuffer(GpuChunk chunk)
    {
        if (!chunk.HasWireBuffer)
        {
            if (chunk.IndexCount == 0)
            {
                chunk.HasWireBuffer = true;
            }
            else
            {
                TerrainGpuIndexData wire = TerrainGpuMeshAdapter.BuildWireIndices(
                    chunk.CpuIndices16, chunk.CpuIndices32);
                chunk.WireIndexCount = wire.Count;
                chunk.WireUses16BitIndices = wire.Uses16BitIndices;
                if (wire.Count > 0)
                {
                    TerrainGpuBufferArena.BufferSlice wireSlice =
                        _terrainGpuBufferArena.UploadIndices(wire);
                    chunk.WireSlice = wireSlice;
                    chunk.WireIndexBytes = (long)wireSlice.DataSize.Bytes;
                    _gpuIndexBytes += chunk.WireIndexBytes;
                }

                chunk.HasWireBuffer = true;
            }
        }

    }

    private void DrawTerrainWireframeDetails(
        VkPipeline pipeline,
        bool useDetailedSurface,
        in TerrainCameraFrustum frustum,
        bool useFrustumCulling,
        float curvatureCullingExpansionMeters,
        in Vector2 cameraPositionXZ,
        float wireframeRadiusMeters)
    {
        if (!useDetailedSurface)
            return;

        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, pipeline);

        foreach (ActiveGpuTerrainChunk active in _activeGpuChunks)
        {
            GpuChunk chunk = active.Chunk;
            if (!IntersectsHorizontalRadius(chunk, cameraPositionXZ, wireframeRadiusMeters) ||
                (useFrustumCulling &&
                 !frustum.Intersects(
                     chunk.BoundsMin, chunk.BoundsMax,
                     curvatureCullingExpansionMeters)))
                continue;

            DrawWireChunk(chunk);
        }
    }

    private void DrawWireChunk(GpuChunk chunk)
    {
        if (!chunk.HasWireBuffer ||
            chunk.WireIndexCount == 0 ||
            chunk.WireSlice is not TerrainGpuBufferArena.BufferSlice wireSlice)
            return;

        chunk.MarkUsed(_frameIndex, _recordingFrameSerial);
        _commandBuffer.BindVertexBuffers(
            0,
            [chunk.VertexSlice.Buffer],
            [chunk.VertexSlice.Offset64]);
        _commandBuffer.BindIndexBuffer(
            wireSlice.Buffer,
            wireSlice.Offset,
            chunk.WireUses16BitIndices ? VkIndexType.UInt16 : VkIndexType.UInt32);
        _commandBuffer.DrawIndexed(
            chunk.WireIndexCount,
            instanceCount: 1,
            firstIndex: 0,
            vertexOffset: 0,
            firstInstance: 0);
    }

    private void DrawGpuRegularWireframeDetails(
        VkPipeline pipeline,
        bool useDetailedSurface,
        Span<float> scenePushConstants,
        in TerrainCameraFrustum frustum,
        bool useFrustumCulling,
        float curvatureCullingExpansionMeters,
        in Vector2 cameraPositionXZ,
        float wireframeRadiusMeters)
    {
        if (!useDetailedSurface)
            return;

        if (_activeGpuOutputPages.Count == 0)
            return;

        if (_pageMaskViaFirstInstance)
        {
            scenePushConstants[19] = 0f;
            _commandBuffer.PushConstants(
                _terrainPipelineLayout,
                VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                0,
                System.Runtime.InteropServices.MemoryMarshal.AsBytes(scenePushConstants));
        }
        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, pipeline);
        foreach (ActiveGpuOutputPage active in _activeGpuOutputPages)
        {
            TerrainGpuOutputPage page = active.Page;
            if (page.IsReleased || !page.IsReady || active.MeshMask == 0 ||
                !IntersectsHorizontalRadius(
                    active.BoundsMin,
                    active.BoundsMax,
                    cameraPositionXZ,
                    wireframeRadiusMeters) ||
                (useFrustumCulling &&
                 !frustum.Intersects(
                     active.BoundsMin,
                     active.BoundsMax,
                     curvatureCullingExpansionMeters)))
                continue;

            page.MarkUsed(_frameIndex, _recordingFrameSerial);
            if (!_pageMaskViaFirstInstance)
            {
                scenePushConstants[19] = BitConverter.UInt32BitsToSingle(active.MeshMask);
                _commandBuffer.PushConstants(
                    _terrainPipelineLayout,
                    VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                    0,
                    System.Runtime.InteropServices.MemoryMarshal.AsBytes(scenePushConstants));
            }
            _commandBuffer.BindVertexBuffers(
                0,
                [page.VertexSlice.Buffer],
                [page.VertexSlice.Offset64]);
            _commandBuffer.DrawIndirect(
                page.AllocatorSlice.Buffer,
                page.DrawIndirectOffset(_frameIndex),
                drawCount: 1,
                stride: (ByteSize32)sizeof(VkDrawIndirectCommand));
        }

    }

    private void RecordGpuOutputPageMasks()
    {
        if (_gpuOutputPagesDirty)
            RebuildActiveGpuOutputPages();
        if (!_pageMaskViaFirstInstance || _activeGpuOutputPages.Count == 0)
            return;

        // The compute finalize pass writes the indirect command first. Order
        // those shader writes before the transfer update of firstInstance.
        VkMemoryBarrier shaderWritesReady = new()
        {
            SrcAccessMask = VkAccessFlags.ShaderWriteBit,
            DstAccessMask = VkAccessFlags.TransferWriteBit
        };
        _commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.ComputeShaderBit,
            VkPipelineStageFlags.TransferBit,
            VkDependencyFlags.None,
            [shaderWritesReady],
            [],
            []);

        bool wroteMasks = false;
        foreach (ActiveGpuOutputPage active in _activeGpuOutputPages)
        {
            TerrainGpuOutputPage page = active.Page;
            if (page.IsReleased || !page.IsReady)
                continue;

            uint previousMask = _frameIndex == 0
                ? page.ActiveMeshMask0
                : page.ActiveMeshMask1;
            if (previousMask == active.MeshMask)
                continue;

            // This frame slot's fence was waited at frame start, so its indirect
            // command can be updated without racing the other in-flight slot.
            // firstInstance is word 5 for slot 0 and word 9 for slot 1.
            ulong offset = checked(
                (ulong)page.AllocatorSlice.Offset.Bytes +
                sizeof(uint) * (5UL + (ulong)_frameIndex * 4UL));
            ByteSize64 destinationOffset = new(offset);
            uint meshMask = active.MeshMask;
            _commandBuffer.PInvoke.vkCmdUpdateBuffer.Invoke(
                _commandBuffer.Handle,
                page.AllocatorSlice.Buffer,
                destinationOffset,
                new ByteSize64(sizeof(uint)),
                &meshMask);

            if (_frameIndex == 0)
                page.ActiveMeshMask0 = meshMask;
            else
                page.ActiveMeshMask1 = meshMask;
            wroteMasks = true;
        }

        if (!wroteMasks)
            return;

        VkMemoryBarrier masksReady = new()
        {
            SrcAccessMask = VkAccessFlags.TransferWriteBit,
            DstAccessMask = VkAccessFlags.IndirectCommandReadBit
        };
        _commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.TransferBit,
            VkPipelineStageFlags.DrawIndirectBit,
            VkDependencyFlags.None,
            [masksReady],
            [],
            []);
    }

    private int DrawTerrainGroups(
        Span<float> scenePushConstants,
        Vector3 baseColor)
    {
        if (_gpuDrawGroups.Count == 0)
            return 0;

        scenePushConstants[8] = baseColor.X;
        scenePushConstants[9] = baseColor.Y;
        scenePushConstants[10] = baseColor.Z;
        _commandBuffer.PushConstants(
            _terrainPipelineLayout,
            VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
            0,
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(scenePushConstants));

        int drawCalls = 0;
        foreach (TerrainGpuDrawCuller.DrawGroup group in _gpuDrawGroups)
        {
            group.MarkUsed(_frameIndex, _recordingFrameSerial);
            _commandBuffer.BindVertexBuffers(
                0,
                [group.VertexSegment.Buffer.VkBuffer],
                [new ByteSize64(0)]);
            _commandBuffer.BindIndexBuffer(
                group.IndexSegment.Buffer.VkBuffer,
                ByteSize.Zero,
                group.Uses16BitIndices ? VkIndexType.UInt16 : VkIndexType.UInt32);
            _commandBuffer.PInvoke.vkCmdDrawIndexedIndirect.Invoke(
                _commandBuffer.Handle,
                group.IndirectSlice.Buffer,
                group.IndirectSlice.Offset64,
                group.DrawCount,
                sizeof(VkDrawIndexedIndirectCommand));
            drawCalls++;
        }

        return drawCalls;
    }

    private int DrawGpuRegularPages(
        Span<float> scenePushConstants,
        Vector3 baseColor)
    {
        if (_activeGpuOutputPages.Count == 0)
            return 0;

        scenePushConstants[8] = baseColor.X;
        scenePushConstants[9] = baseColor.Y;
        scenePushConstants[10] = baseColor.Z;
        if (_pageMaskViaFirstInstance)
        {
            scenePushConstants[19] = 0f;
            _commandBuffer.PushConstants(
                _terrainPipelineLayout,
                VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                0,
                System.Runtime.InteropServices.MemoryMarshal.AsBytes(scenePushConstants));
        }

        int drawCalls = 0;
        foreach (ActiveGpuOutputPage active in _activeGpuOutputPages)
        {
            TerrainGpuOutputPage page = active.Page;
            if (page.IsReleased || !page.IsReady || active.MeshMask == 0)
                continue;

            // GPU pages are not rejected by CPU frustum tests. The vertex shader
            // transforms every emitted vertex to clip-space; Vulkan clips geometry.

            page.MarkUsed(_frameIndex, _recordingFrameSerial);
            if (!_pageMaskViaFirstInstance)
            {
                scenePushConstants[19] = BitConverter.UInt32BitsToSingle(active.MeshMask);
                _commandBuffer.PushConstants(
                    _terrainPipelineLayout,
                    VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
                    0,
                    System.Runtime.InteropServices.MemoryMarshal.AsBytes(scenePushConstants));
            }
            _commandBuffer.BindVertexBuffers(
                0,
                [page.VertexSlice.Buffer],
                [page.VertexSlice.Offset64]);
            _commandBuffer.DrawIndirect(
                page.AllocatorSlice.Buffer,
                page.DrawIndirectOffset(_frameIndex),
                drawCount: 1,
                stride: (ByteSize32)sizeof(VkDrawIndirectCommand));
            drawCalls++;
        }

        return drawCalls;
    }

    private int DrawTerrainChunk(
        GpuChunk chunk,
        Span<float> scenePushConstants,
        Vector3 baseColor)
    {
        chunk.MarkUsed(_frameIndex, _recordingFrameSerial);

        scenePushConstants[8] = baseColor.X;
        scenePushConstants[9] = baseColor.Y;
        scenePushConstants[10] = baseColor.Z;
        _commandBuffer.PushConstants(
            _terrainPipelineLayout,
            VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit,
            0,
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(scenePushConstants));

        int drawCalls = 0;
        if (chunk.IndexCount > 0)
        {
            _commandBuffer.BindVertexBuffers(
                0,
                [chunk.VertexSlice.Buffer],
                [chunk.VertexSlice.Offset64]);
            _commandBuffer.BindIndexBuffer(
                chunk.IndexSlice.Buffer,
                chunk.IndexSlice.Offset,
                chunk.Uses16BitIndices ? VkIndexType.UInt16 : VkIndexType.UInt32);
            _commandBuffer.DrawIndexed(
                chunk.IndexCount,
                instanceCount: 1,
                firstIndex: 0,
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
        public TerrainGpuBufferArena.BufferSlice VertexSlice { get; }
        public TerrainGpuBufferArena.BufferSlice IndexSlice { get; }
        public TerrainGpuRegularMesh? GpuRegularMesh { get; }
        public TerrainGpuDrawCuller.DrawGroup? DrawGroup { get; set; }
        public TerrainDrawRange[] DrawRanges { get; }
        public TerrainMeshletBounds[] Meshlets { get; }
        public ulong GeometryHash { get; }
        private readonly int _cpuVertexCount;
        private readonly long _cpuVertexBytes;
        private readonly int _cpuTriangleCount;
        public int VertexCount =>
            _cpuVertexCount + (GpuRegularMesh?.VertexCapacity ?? 0);
        public long VertexBytes => _cpuVertexBytes;
        public long IndexBytes { get; }
        public int TriangleCount =>
            _cpuTriangleCount + (GpuRegularMesh?.TriangleCount ?? 0);
        public Vector3 BoundsMin { get; }
        public Vector3 BoundsMax { get; }

        public TerrainGpuBufferArena.BufferSlice? WireSlice { get; set; }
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
            TerrainGpuBufferArena.BufferSlice vertexSlice,
            TerrainGpuBufferArena.BufferSlice indexSlice,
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
            long previewRevision,
            TerrainGpuRegularMesh? gpuRegularMesh)
        {
            BasePacket = basePacket;
            VisualPacket = packet;
            FastLodPreviewRevision = previewRevision;
            VertexSlice = vertexSlice;
            IndexSlice = indexSlice;
            GpuRegularMesh = gpuRegularMesh;
            DrawRanges = drawRanges;
            Meshlets = meshlets;
            GeometryHash = geometryHash;
            _cpuVertexCount = vertexCount;
            _cpuVertexBytes = vertexBytes;
            IndexBytes = indexBytes;
            _cpuTriangleCount = triangleCount;
            Uses16BitIndices = uses16BitIndices;
            IndexCount = indexCount;
            CpuIndices16 = cpuIndices16;
            CpuIndices32 = cpuIndices32;
            CpuIndexBytes = cpuIndices16 is not null
                ? (long)cpuIndices16.Length * sizeof(ushort)
                : (long)(cpuIndices32?.Length ?? 0) * sizeof(uint);

            Vector3 minimum;
            Vector3 maximum;
            if (packet.Positions.Length == 0)
            {
                minimum = gpuRegularMesh?.BoundsMin ?? Vector3.Zero;
                maximum = gpuRegularMesh?.BoundsMax ?? Vector3.Zero;
            }
            else
            {
                minimum = packet.Positions[0];
                maximum = minimum;
                for (int i = 1; i < packet.Positions.Length; i++)
                {
                    minimum = Vector3.Min(minimum, packet.Positions[i]);
                    maximum = Vector3.Max(maximum, packet.Positions[i]);
                }
            }

            // CPU packet bounds contain only transition faces in GPU-mesh mode.
            // Union them with the complete regular-node bounds before frustum culling.
            if (gpuRegularMesh is not null)
            {
                minimum = Vector3.Min(minimum, gpuRegularMesh.BoundsMin);
                maximum = Vector3.Max(maximum, gpuRegularMesh.BoundsMax);
            }

            BoundsMin = minimum;
            BoundsMax = maximum;
        }
    }
}
