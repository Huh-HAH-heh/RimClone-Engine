using System.Buffers;
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;

using Brutal;
using Brutal.ShaderCApi;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;

using RimClone.Engine.Diagnostics;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.Graphics;

/// <summary>
/// Unified batch GPU Transvoxel mesher. Up to 32 nodes share contiguous
/// sample, node and job SSBOs, one descriptor set, a common prefix scan and a
/// shared bounded output page. CPU owns world authority and high-level LOD policy.
/// </summary>
internal sealed unsafe class TerrainGpuBatchMesher : IDisposable
{
    private const int BindingCount = 10;
    private const int WorkgroupSize = 64;
    private const int MaximumJobsPerFrame = 256;
    private const int MaximumBatchesPerFrame = 8;
    internal const int MaximumMeshesPerOutputPage = 32;
    // Each page holds up to 32 nodes. At most eight batches are recorded per frame,
    // bounding CPU command recording, status copies, staging and descriptor pressure.
    private const ulong InitialOutputPageBytes = 256UL * 1024UL;
    private const ulong MaximumOutputPageBytes = 64UL * 1024UL * 1024UL;
    private const int DescriptorPageSets = 256;
    private const int CountReadbackBytes = sizeof(uint) * 2;
    private const int MaxRegularTrianglesPerCell = 5;
    internal const int VertexStrideBytes = 32;
    private const int BatchJobWords = 5;
    private const int BatchNodeWords = 29;
    private const int PushConstantBytes = 18 * sizeof(uint);

    private sealed class DescriptorPage
    {
        public DescriptorPoolEx Pool { get; }
        public List<VkDescriptorSet> Sets { get; } = new(DescriptorPageSets);
        public int Used { get; set; }

        public DescriptorPage(DescriptorPoolEx pool) => Pool = pool;
    }

    private sealed class FrameSlot
    {
        public readonly List<DescriptorPage> Pages = new(2);
        public readonly List<TerrainGpuRegularMesh> Jobs = new(MaximumJobsPerFrame);
        public readonly List<TerrainGpuOutputPage> OutputPages = new(8);
        public readonly List<PendingBatch> Batches = new(8);
        public readonly List<TerrainGpuBufferArena.BufferSlice> BatchSlices = new(24);
        public VkBuffer CountBuffer;
        public VmaAllocation CountAllocation;
        public VmaAllocationInfo CountInfo;
    }

    private sealed class PendingBatch
    {
        public required TerrainGpuRegularMesh[] Meshes { get; init; }
        public required int JobCount { get; init; }
        public required int MaxCellWork { get; init; }
        public required int MaxSdfInvocations { get; init; }
        public required bool HasProceduralSdf { get; init; }
        public required VkDescriptorSet DescriptorSet { get; init; }
    }

    private readonly DeviceEx _device;
    private readonly VmaAllocator _allocator;
    private readonly TerrainGpuBufferArena _arena;
    private readonly ulong _countStrideBytes;
    private readonly int _countStrideWords;
    private readonly ConcurrentQueue<TerrainGpuRegularMesh> _pending = new();
    private readonly ConcurrentQueue<(TerrainLodNodeKey Node, byte TransitionMask)> _failedNodes = new();
    private readonly FrameSlot[] _frameSlots = [new(), new()];
    private TerrainGpuOutputPage? _enqueuePage;

    private DescriptorSetLayoutEx? _descriptorSetLayout;
    private VkPipelineLayout _pipelineLayout;
    private VkPipeline _pipeline;
    private VkPipeline _proceduralSdfPipeline;
    private VkPipeline _regularCountPipeline;
    private VkPipeline _regularPrefixSumPipeline;
    private VkPipeline _regularFinalizePipeline;
    private TerrainGpuBufferArena.BufferSlice _regularLookupTable;
    private TerrainGpuBufferArena.BufferSlice _transitionLookupTable;
    private TerrainGpuBufferArena.BufferSlice _dummyEditOverridesSlice;
    private TerrainGpuSourcePageCache? _sourcePageCache;
    private bool _proceduralSdfAvailable;
    private uint _nextNodeGeneration;
    private bool _disposed;

    public TerrainGpuBatchMesher(
        DeviceEx device,
        VmaAllocator allocator,
        TerrainGpuBufferArena arena,
        ByteSize64 storageBufferOffsetAlignment)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(allocator);
        ArgumentNullException.ThrowIfNull(arena);
        _device = device;
        _allocator = allocator;
        _arena = arena;

        ulong alignmentBytes = Math.Max(
            (ulong)sizeof(uint),
            (ulong)storageBufferOffsetAlignment.Bytes);
        _countStrideBytes = checked(
            ((CountReadbackBytes + alignmentBytes - 1UL) / alignmentBytes) * alignmentBytes);
        _countStrideWords = checked((int)(_countStrideBytes / sizeof(uint)));

        if (System.Runtime.CompilerServices.Unsafe.SizeOf<TerrainGpuVertex>() != VertexStrideBytes)
            throw new InvalidOperationException(
                $"GPU terrain vertex stride mismatch. Shader writes {VertexStrideBytes} bytes, " +
                $"but TerrainGpuVertex occupies {System.Runtime.CompilerServices.Unsafe.SizeOf<TerrainGpuVertex>()} bytes.");

        try
        {
            CreateDescriptorLayout();
            CreatePipelineLayout();
            CreatePipeline();
            CreateCountSupport();

            BuildRegularTables(
                out uint[] classes,
                out uint[] cells,
                out uint[] vertices,
                out _);
            uint[] lookup = new uint[classes.Length + cells.Length + vertices.Length];
            classes.CopyTo(lookup, 0);
            cells.CopyTo(lookup, classes.Length);
            vertices.CopyTo(lookup, classes.Length + cells.Length);
            _regularLookupTable = _arena.UploadStorage<uint>(lookup);
            BuildTransitionTables(out uint[] transitionLookup);
            _transitionLookupTable = _arena.UploadStorage<uint>(transitionLookup);
            _dummyEditOverridesSlice = _arena.UploadStorage<uint>([0u, 0u, 0u]);

            if (TerrainGpuSourceSampleBlock.ProceduralSdfRequested)
            {
                _sourcePageCache = new TerrainGpuSourcePageCache(_arena);
                CreateProceduralSdfSupport();
            }

            if (_proceduralSdfAvailable)
                TerrainGpuSourceSampleBlock.EnableProceduralSdf();
        }
        catch
        {
            TerrainGpuSourceSampleBlock.DisableProceduralSdf();
            Dispose();
            throw;
        }
    }

    public TerrainGpuRegularMesh? Enqueue(TerrainGpuSourceSampleBlock samples)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(samples);

        bool deferOutput = samples.EvaluateProceduralSdfOnGpu && _proceduralSdfAvailable;
        if (samples.SampleCount <= 0 ||
            (!samples.EvaluateProceduralSdfOnGpu && samples.MaterialFlags.IsEmpty))
        {
            samples.Dispose();
            return null;
        }

        TerrainGpuSourcePageCache.SourceTable? sourceTable = null;
        uint[]? sourcePageSlots = null;
        int sourcePageSlotCount = 0;
        uint[]? packedSamples = null;
        TerrainGpuOutputPage? outputPage = null;
        TerrainGpuRegularMesh? createdMesh = null;

        try
        {
            int mainWordCount = checked(samples.SampleCount * 2);
            int facePoints = checked(samples.ChunkCells * 2 + 3);
            int faceSampleCount = checked(facePoints * facePoints);
            int faceWordCount = samples.TransitionMask == 0
                ? 0
                : checked(BitOperations.PopCount((uint)samples.TransitionMask) *
                    3 * faceSampleCount * 2);
            int packedWordCount = checked(mainWordCount + faceWordCount);

            if (!deferOutput)
                packedSamples = ArrayPool<uint>.Shared.Rent(packedWordCount);
            if (deferOutput)
            {
                if (_sourcePageCache is not null &&
                    samples.Source is TerrainTileSnapshot source)
                {
                    sourceTable = _sourcePageCache.AcquireSourceTable(source);
                    _sourcePageCache.AcquireNodePages(
                        sourceTable, source, samples.PointsPerAxis,
                        samples.MinVoxelX, samples.MinVoxelY, samples.MinVoxelZ,
                        samples.LodStep, out sourcePageSlots, out sourcePageSlotCount);
                }
            }
            else
            {
                uint[] destination = packedSamples ??
                    throw new InvalidOperationException("CPU-sampled batch input buffer was not allocated.");
                ReadOnlySpan<float> sourceSamples = samples.Samples;
                ReadOnlySpan<uint> sourceMaterials = samples.MaterialFlags;
                for (int i = 0; i < samples.SampleCount; i++)
                {
                    destination[i * 2] = BitConverter.SingleToUInt32Bits(sourceSamples[i]);
                    destination[i * 2 + 1] = sourceMaterials[i];
                }

                if (faceWordCount > 0)
                {
                    ReadOnlySpan<uint> faceSamples = samples.FaceSamples;
                    if (faceSamples.Length != faceWordCount)
                        throw new InvalidOperationException(
                            $"GPU transition face payload has {faceSamples.Length} words; expected {faceWordCount}.");
                    faceSamples.CopyTo(destination.AsSpan(mainWordCount, faceWordCount));
                }
            }

            outputPage = GetWritableOutputPage(sourceTable);
            createdMesh = new TerrainGpuRegularMesh(
                _arena, outputPage, default, default, ownsNodeSlice: false,
                _sourcePageCache, sourceTable, sourcePageSlots, sourcePageSlotCount,
                default, default, samples.RequiredTriangleCount, samples.HasCpuCountReference,
                samples.Node, samples.ChunkCells, samples.PointsPerAxis,
                samples.MinVoxelX, samples.MinVoxelY, samples.MinVoxelZ, samples.LodStep,
                samples.OriginMeters, samples.SampleSpacingMeters,
                samples.WidthMeters, samples.DepthMeters, deferOutput,
                samples.WidthSamples, samples.HeightSamples, samples.DepthSamples,
                samples.TransitionMask, samples.GeometryHash,
                samples.BoundsMin, samples.BoundsMax,
                packedSamples, packedWordCount, samples.SourceVersion);

            packedSamples = null;
            sourceTable = null;
            sourcePageSlots = null;
            sourcePageSlotCount = 0;

            outputPage.Add(createdMesh);
            if (outputPage.IsFull)
                _enqueuePage = null;

            _pending.Enqueue(createdMesh);
            samples.Dispose();
            return createdMesh;
        }
        catch
        {
            if (createdMesh is not null)
                createdMesh.ReleaseAll();
            else
            {
                if (packedSamples is not null)
                    ArrayPool<uint>.Shared.Return(packedSamples, clearArray: false);
                if (sourcePageSlots is not null)
                    _sourcePageCache?.ReleasePageReferences(sourcePageSlots, sourcePageSlotCount);
                if (sourceTable is not null)
                    _sourcePageCache?.ReleaseSourceTable(sourceTable);
            }

            if (outputPage is not null && outputPage.MeshCount == 0)
                outputPage.Release();
            samples.Dispose();
            throw;
        }
    }

    private TerrainGpuOutputPage GetWritableOutputPage(
        TerrainGpuSourcePageCache.SourceTable? sourceTable)
    {
        if (_enqueuePage is null || _enqueuePage.IsReleased ||
            _enqueuePage.IsSealed || _enqueuePage.IsFull ||
            !ReferenceEquals(_enqueuePage.SourceTable, sourceTable))
        {
            _enqueuePage = new TerrainGpuOutputPage(
                _arena, InitialOutputPageBytes, sourceTable);
        }

        return _enqueuePage;
    }

    /// <summary>
    /// Runs the complete regular-cell transaction on the GPU:
    /// SDF -> topology count -> page allocation -> vertex emission.
    /// Only one page-level allocator status is copied back after the frame fence.
    /// No per-node geometry count or allocation decision returns to the CPU.
    /// </summary>
    public void PrepareNext(int frameIndex)
    {
        if (_disposed) return;
        FrameSlot slot = _frameSlots[frameIndex];

        while (slot.Batches.Count < MaximumBatchesPerFrame &&
               slot.Jobs.Count < MaximumJobsPerFrame &&
               _pending.TryPeek(out TerrainGpuRegularMesh? first))
        {
            TerrainGpuOutputPage page = first.OutputPage;
            if (slot.Jobs.Count + page.MeshCount > MaximumJobsPerFrame)
                break;

            while (_pending.TryPeek(out TerrainGpuRegularMesh? queued) &&
                   ReferenceEquals(queued.OutputPage, page))
                _pending.TryDequeue(out _);
            if (page.IsReleased) continue;

            page.Seal();
            if (ReferenceEquals(_enqueuePage, page))
                _enqueuePage = null;
            int pageMeshCount = page.MeshCount;
            TerrainGpuRegularMesh[] activeMeshes =
                ArrayPool<TerrainGpuRegularMesh>.Shared.Rent(Math.Max(1, pageMeshCount));
            page.CopyMeshesTo(activeMeshes.AsSpan(0, pageMeshCount));
            int activeCount = 0;
            for (int i = 0; i < pageMeshCount; i++)
            {
                TerrainGpuRegularMesh mesh = activeMeshes[i];
                if (mesh.IsReleased) continue;
                if (mesh.IsRetired) { mesh.ReleaseAll(); continue; }
                activeMeshes[activeCount++] = mesh;
            }

            if (activeCount == 0)
            {
                ArrayPool<TerrainGpuRegularMesh>.Shared.Return(activeMeshes, clearArray: true);
                page.Release();
                continue;
            }

            try
            {
                PendingBatch batch = BuildBatch(slot, page, activeMeshes, activeCount);
                page.ReadbackIndex = slot.OutputPages.Count;
                page.RecordedJobs = activeCount;
                slot.OutputPages.Add(page);
                for (int i = 0; i < activeCount; i++)
                    slot.Jobs.Add(activeMeshes[i]);
                slot.Batches.Add(batch);
            }
            catch
            {
                ArrayPool<TerrainGpuRegularMesh>.Shared.Return(activeMeshes, clearArray: true);
                throw;
            }
        }
    }

    private PendingBatch BuildBatch(
        FrameSlot slot, TerrainGpuOutputPage page,
        TerrainGpuRegularMesh[] meshes, int jobCount)
    {
        int totalSampleWords = 0, maxCellWork = 0, maxSdfInvocations = 0;
        bool hasProceduralSdf = false;
        for (int i = 0; i < jobCount; i++)
        {
            TerrainGpuRegularMesh mesh = meshes[i];
            if (mesh.PackedSampleWordCount <= 0 ||
                (!mesh.EvaluateProceduralSdfOnGpu && mesh.PackedSamples is null))
                throw new InvalidOperationException(
                    $"GPU terrain node {mesh.Node} has no retained batch source payload.");
            totalSampleWords = checked(totalSampleWords + mesh.PackedSampleWordCount);
            int cells = mesh.ChunkCells;
            maxCellWork = Math.Max(maxCellWork, checked(cells * cells * cells +
                BitOperations.PopCount((uint)mesh.TransitionMask) * cells * cells));
            if (mesh.EvaluateProceduralSdfOnGpu)
            {
                hasProceduralSdf = true;
                int facePoints = checked(cells * 2 + 3);
                maxSdfInvocations = Math.Max(maxSdfInvocations, checked(
                    mesh.PointsPerAxis * mesh.PointsPerAxis * mesh.PointsPerAxis +
                    BitOperations.PopCount((uint)mesh.TransitionMask) * 3 * facePoints * facePoints));
            }
        }

        if (totalSampleWords <= 0 || (totalSampleWords & 1) != 0)
            throw new InvalidOperationException("GPU terrain batch has an invalid source-word count.");

        uint[] packed = ArrayPool<uint>.Shared.Rent(totalSampleWords);
        uint[] jobWords = ArrayPool<uint>.Shared.Rent(checked(jobCount * BatchJobWords));
        uint[] nodeWords = ArrayPool<uint>.Shared.Rent(checked(jobCount * BatchNodeWords));
        TerrainGpuBufferArena.BufferSlice sampleSlice = default, jobSlice = default, nodeSlice = default;
        try
        {
            jobWords.AsSpan(0, jobCount * BatchJobWords).Clear();
            int wordOffset = 0;
            uint sampleRecordOffset = 0;
            for (int i = 0; i < jobCount; i++)
            {
                TerrainGpuRegularMesh mesh = meshes[i];
                if (mesh.PackedSamples is uint[] nodeSamples)
                    nodeSamples.AsSpan(0, mesh.PackedSampleWordCount)
                        .CopyTo(packed.AsSpan(wordOffset, mesh.PackedSampleWordCount));
                else
                    packed.AsSpan(wordOffset, mesh.PackedSampleWordCount).Clear();
                WriteNodeRecord(
                    nodeWords.AsSpan(i * BatchNodeWords, BatchNodeWords),
                    mesh, sampleRecordOffset, page.CapacityVertices);
                wordOffset = checked(wordOffset + mesh.PackedSampleWordCount);
                sampleRecordOffset = checked(sampleRecordOffset +
                    (uint)(mesh.PackedSampleWordCount / 2));
            }

            sampleSlice = _arena.UploadStorage<uint>(packed.AsSpan(0, totalSampleWords));
            jobSlice = _arena.UploadStorage<uint>(jobWords.AsSpan(0, jobCount * BatchJobWords));
            nodeSlice = _arena.UploadStorage<uint>(nodeWords.AsSpan(0, jobCount * BatchNodeWords));
            if (!page.AllocatorInitialized)
            {
                _arena.FillStorage(page.AllocatorSlice, 0u);
                page.AllocatorInitialized = true;
            }

            VkDescriptorSet descriptorSet = AllocateDescriptorSet(slot);
            UpdateBatchDescriptorSet(
                descriptorSet, page, meshes[0].SourceTable,
                sampleSlice, jobSlice, nodeSlice);
            page.LastDescriptorSet = descriptorSet;
            slot.BatchSlices.Add(sampleSlice);
            slot.BatchSlices.Add(jobSlice);
            slot.BatchSlices.Add(nodeSlice);

            return new PendingBatch
            {
                Meshes = meshes, JobCount = jobCount,
                MaxCellWork = maxCellWork,
                MaxSdfInvocations = maxSdfInvocations,
                HasProceduralSdf = hasProceduralSdf,
                DescriptorSet = descriptorSet
            };
        }
        catch
        {
            if (sampleSlice.Segment is not null) _arena.FreeAfterUploads(sampleSlice);
            if (jobSlice.Segment is not null) _arena.FreeAfterUploads(jobSlice);
            if (nodeSlice.Segment is not null) _arena.FreeAfterUploads(nodeSlice);
            throw;
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(packed, clearArray: false);
            ArrayPool<uint>.Shared.Return(jobWords, clearArray: false);
            ArrayPool<uint>.Shared.Return(nodeWords, clearArray: false);
        }
    }

    private void WriteNodeRecord(
        Span<uint> node, TerrainGpuRegularMesh mesh,
        uint sampleRecordOffset, uint outputCapacity)
    {
        if (node.Length < BatchNodeWords)
            throw new ArgumentException("GPU terrain batch node record is too small.", nameof(node));
        uint blocksX = checked((uint)((mesh.WidthSamples + TerrainGrid.StorageBlockSize - 1) / TerrainGrid.StorageBlockSize));
        uint blocksY = checked((uint)((mesh.HeightSamples + TerrainGrid.StorageBlockSize - 1) / TerrainGrid.StorageBlockSize));
        uint blocksZ = checked((uint)((mesh.DepthSamples + TerrainGrid.StorageBlockSize - 1) / TerrainGrid.StorageBlockSize));
        TerrainGpuSourcePageCache.SourceTable? table = mesh.SourceTable;
        if (table is not null &&
            (table.BlocksX != blocksX || table.BlocksY != blocksY || table.BlocksZ != blocksZ))
            throw new InvalidOperationException("GPU batch source table dimensions do not match its node record.");

        uint generation = unchecked(++_nextNodeGeneration);
        if (generation == 0u) generation = unchecked(++_nextNodeGeneration);
        node[..BatchNodeWords].Clear();
        node[0] = checked((uint)mesh.ChunkCells);
        node[1] = checked((uint)mesh.PointsPerAxis);
        node[2] = unchecked((uint)mesh.MinVoxelX);
        node[3] = unchecked((uint)mesh.MinVoxelY);
        node[4] = unchecked((uint)mesh.MinVoxelZ);
        node[5] = checked((uint)mesh.LodStep);
        node[6] = BitConverter.SingleToUInt32Bits(mesh.OriginMeters.X);
        node[7] = BitConverter.SingleToUInt32Bits(mesh.OriginMeters.Y);
        node[8] = BitConverter.SingleToUInt32Bits(mesh.OriginMeters.Z);
        node[9] = BitConverter.SingleToUInt32Bits(mesh.SampleSpacingMeters);
        node[10] = mesh.TransitionMask;
        node[11] = mesh.SourcePageSlotCount > 0 ? 1u : 0u;
        node[12] = BitConverter.SingleToUInt32Bits(mesh.WidthMeters);
        node[13] = BitConverter.SingleToUInt32Bits(mesh.DepthMeters);
        node[14] = checked((uint)mesh.WidthSamples);
        node[15] = checked((uint)mesh.HeightSamples);
        node[16] = checked((uint)mesh.DepthSamples);
        node[17] = mesh.EvaluateProceduralSdfOnGpu ? 1u : 0u;
        node[18] = blocksX; node[19] = blocksY; node[20] = blocksZ;
        node[21] = table?.Generation ?? 0u;
        node[22] = unchecked((uint)mesh.SourceVersion);
        node[23] = unchecked((uint)((ulong)mesh.SourceVersion >> 32));
        node[24] = generation;
        node[25] = checked((uint)mesh.SourcePageSlotCount);
        node[26] = sampleRecordOffset;
        node[27] = checked((uint)mesh.PageMeshIndex);
        node[28] = outputCapacity;
    }

    public int RecordNext(CommandBuffer commandBuffer, int frameIndex, long frameSerial)
    {
        if (_disposed) return 0;
        FrameSlot slot = _frameSlots[frameIndex];
        if (slot.Batches.Count == 0) return 0;

        Span<uint> statusWords = new(
            (void*)slot.CountInfo.PMappedData,
            MaximumBatchesPerFrame * _countStrideWords);
        statusWords.Clear();
        VkResult flush = _allocator.FlushAllocation(
            slot.CountAllocation, ByteSize.Zero, ByteSize.Of<uint>(statusWords.Length));
        if (flush != VkResult.Success)
            throw new InvalidOperationException($"GPU terrain page-status flush failed: {flush}.");

        VkBufferMemoryBarrier hostWrites = new()
        {
            SrcAccessMask = VkAccessFlags.HostWriteBit,
            DstAccessMask = VkAccessFlags.TransferWriteBit,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Buffer = slot.CountBuffer,
            Offset = ByteSize.Zero,
            Size = ByteSize.Of<uint>(statusWords.Length)
        };
        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.HostBit, VkPipelineStageFlags.TransferBit,
            VkDependencyFlags.None, [], [hostWrites], []);

        int dispatchedJobs = 0;
        int sdfBatches = 0;
        foreach (PendingBatch batch in slot.Batches)
        {
            Span<VkDescriptorSet> sets = stackalloc VkDescriptorSet[1] { batch.DescriptorSet };
            if (batch.HasProceduralSdf)
            {
                commandBuffer.BindPipeline(VkPipelineBindPoint.Compute, _proceduralSdfPipeline);
                commandBuffer.BindDescriptorSets(
                    VkPipelineBindPoint.Compute, _pipelineLayout, 0, sets, Span<ByteSize32>.Empty);
                commandBuffer.Dispatch(
                    (batch.MaxSdfInvocations + WorkgroupSize - 1) / WorkgroupSize,
                    batch.JobCount, 1);
                sdfBatches++;
                VkMemoryBarrier sourceReady = new()
                {
                    SrcAccessMask = VkAccessFlags.ShaderWriteBit,
                    DstAccessMask = VkAccessFlags.ShaderReadBit
                };
                commandBuffer.PipelineBarrier(
                    VkPipelineStageFlags.ComputeShaderBit, VkPipelineStageFlags.ComputeShaderBit,
                    VkDependencyFlags.None, [sourceReady], [], []);
            }

            commandBuffer.BindPipeline(VkPipelineBindPoint.Compute, _regularCountPipeline);
            commandBuffer.BindDescriptorSets(
                VkPipelineBindPoint.Compute, _pipelineLayout, 0, sets, Span<ByteSize32>.Empty);
            commandBuffer.Dispatch(
                (batch.MaxCellWork + WorkgroupSize - 1) / WorkgroupSize,
                batch.JobCount, 1);

            VkMemoryBarrier countReady = new()
            {
                SrcAccessMask = VkAccessFlags.ShaderWriteBit,
                DstAccessMask = VkAccessFlags.ShaderReadBit | VkAccessFlags.ShaderWriteBit
            };
            commandBuffer.PipelineBarrier(
                VkPipelineStageFlags.ComputeShaderBit, VkPipelineStageFlags.ComputeShaderBit,
                VkDependencyFlags.None, [countReady], [], []);

            commandBuffer.BindPipeline(VkPipelineBindPoint.Compute, _regularPrefixSumPipeline);
            commandBuffer.BindDescriptorSets(
                VkPipelineBindPoint.Compute, _pipelineLayout, 0, sets, Span<ByteSize32>.Empty);
            Span<uint> prefixConstants = stackalloc uint[2]
            {
                checked((uint)batch.JobCount),
                batch.Meshes[0].OutputPage.CapacityVertices
            };
            commandBuffer.PushConstants(
                _pipelineLayout, VkShaderStageFlags.ComputeBit, 0,
                MemoryMarshal.AsBytes(prefixConstants));
            commandBuffer.Dispatch(1, 1, 1);

            VkMemoryBarrier prefixReady = new()
            {
                SrcAccessMask = VkAccessFlags.ShaderWriteBit,
                DstAccessMask = VkAccessFlags.ShaderReadBit | VkAccessFlags.ShaderWriteBit
            };
            commandBuffer.PipelineBarrier(
                VkPipelineStageFlags.ComputeShaderBit, VkPipelineStageFlags.ComputeShaderBit,
                VkDependencyFlags.None, [prefixReady], [], []);

            commandBuffer.BindPipeline(VkPipelineBindPoint.Compute, _pipeline);
            commandBuffer.BindDescriptorSets(
                VkPipelineBindPoint.Compute, _pipelineLayout, 0, sets, Span<ByteSize32>.Empty);
            commandBuffer.Dispatch(
                (batch.MaxCellWork + WorkgroupSize - 1) / WorkgroupSize,
                batch.JobCount, 1);

            TerrainGpuOutputPage page = batch.Meshes[0].OutputPage;
            RecordPageStatusReadback(commandBuffer, slot, page, batch.DescriptorSet);
            for (int i = 0; i < batch.JobCount; i++)
            {
                batch.Meshes[i].MarkComputeUsed(frameIndex, frameSerial);
                dispatchedJobs++;
            }
        }

        if (dispatchedJobs > 0)
        {
            VkMemoryBarrier geometryReady = new()
            {
                SrcAccessMask = VkAccessFlags.ShaderWriteBit,
                DstAccessMask = VkAccessFlags.VertexAttributeReadBit |
                    VkAccessFlags.IndirectCommandReadBit
            };
            commandBuffer.PipelineBarrier(
                VkPipelineStageFlags.ComputeShaderBit,
                VkPipelineStageFlags.VertexInputBit | VkPipelineStageFlags.DrawIndirectBit,
                VkDependencyFlags.None, [geometryReady], [], []);

            TerrainDiagnostics.Gpu(
                $"GPU_TERRAIN_BATCH batches={slot.Batches.Count} jobs={dispatchedJobs} " +
                $"proceduralSdfBatches={sdfBatches} " +
                $"dispatches={slot.Batches.Count * 4 + sdfBatches} " +
                "count=GPU prefix=GPU allocation=GPU emission=GPU");
        }
        return dispatchedJobs;
    }

    private void RecordPageStatusReadback(
        CommandBuffer commandBuffer,
        FrameSlot slot,
        TerrainGpuOutputPage outputPage,
        VkDescriptorSet descriptorSet)
    {
        if (outputPage.ReadbackRecorded || outputPage.MeshCount == 0)
            return;

        outputPage.ReadbackRecorded = true;
        ulong destinationOffset = checked((ulong)outputPage.ReadbackIndex * _countStrideBytes);

        VkMemoryBarrier emissionReady = new()
        {
            SrcAccessMask = VkAccessFlags.ShaderWriteBit,
            DstAccessMask = VkAccessFlags.ShaderReadBit | VkAccessFlags.ShaderWriteBit
        };
        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.ComputeShaderBit,
            VkPipelineStageFlags.ComputeShaderBit,
            VkDependencyFlags.None,
            [emissionReady],
            [],
            []);

        Span<VkDescriptorSet> sets = stackalloc VkDescriptorSet[1] { descriptorSet };
        commandBuffer.BindPipeline(
            VkPipelineBindPoint.Compute,
            _regularFinalizePipeline);
        commandBuffer.BindDescriptorSets(
            VkPipelineBindPoint.Compute,
            _pipelineLayout,
            0,
            sets,
            Span<ByteSize32>.Empty);
        Span<uint> finalizeConstants = stackalloc uint[1]
        {
            checked((uint)outputPage.RecordedJobs)
        };
        commandBuffer.PushConstants(
            _pipelineLayout,
            VkShaderStageFlags.ComputeBit,
            0,
            MemoryMarshal.AsBytes(finalizeConstants));
        commandBuffer.Dispatch(1, 1, 1);

        VkBufferMemoryBarrier allocatorReady = new()
        {
            SrcAccessMask = VkAccessFlags.ShaderWriteBit,
            DstAccessMask = VkAccessFlags.TransferReadBit |
                VkAccessFlags.IndirectCommandReadBit,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Buffer = outputPage.AllocatorSlice.Buffer,
            Offset = outputPage.AllocatorSlice.Offset,
            Size = outputPage.AllocatorSlice.DataSize
        };
        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.ComputeShaderBit,
            VkPipelineStageFlags.TransferBit |
                VkPipelineStageFlags.DrawIndirectBit,
            VkDependencyFlags.None,
            [],
            [allocatorReady],
            []);

        commandBuffer.CopyBuffer(
            outputPage.AllocatorSlice.Buffer,
            slot.CountBuffer,
            new VkBufferCopy
            {
                SrcOffset = outputPage.AllocatorSlice.Offset64,
                DstOffset = new ByteSize64(destinationOffset),
                Size = new ByteSize64((ulong)CountReadbackBytes)
            });

        VkBufferMemoryBarrier statusReady = new()
        {
            SrcAccessMask = VkAccessFlags.TransferWriteBit,
            DstAccessMask = VkAccessFlags.HostReadBit,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Buffer = slot.CountBuffer,
            Offset = ByteSize.Of((nuint)destinationOffset),
            Size = ByteSize.Of<uint>(2)
        };
        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.TransferBit,
            VkPipelineStageFlags.HostBit,
            VkDependencyFlags.None,
            [],
            [statusReady],
            []);
    }

    public void TrimSourceTablesAfterUploads()
    {
        if (_disposed || _arena.PendingCopies != 0)
            return;
        _sourcePageCache?.TrimIdleTablesAfterUploads();
    }

    public bool TryDequeueFailure(
        out TerrainLodNodeKey node,
        out byte transitionMask)
    {
        if (_failedNodes.TryDequeue(out var failure))
        {
            node = failure.Node;
            transitionMask = failure.TransitionMask;
            return true;
        }

        node = default;
        transitionMask = 0;
        return false;
    }

    private void FailOutputPageToCpu(
        TerrainGpuOutputPage outputPage,
        string reason)
    {
        TerrainGpuRegularMesh[] meshes = outputPage.GetMeshes();
        int failed = 0;
        foreach (TerrainGpuRegularMesh mesh in meshes)
        {
            if (mesh.IsReleased)
                continue;
            if (mesh.IsRetired)
            {
                mesh.ReleaseAll();
                continue;
            }

            _failedNodes.Enqueue((mesh.Node, mesh.TransitionMask));
            mesh.ReleaseAll();
            failed++;
        }

        TerrainDiagnostics.Gpu(
            $"GPU_TERRAIN_PAGE_PARITY_FAILED nodes={failed} reason={reason} " +
            "fallback=cpu-transvoxel");
    }

    private void RetryOutputPage(
        TerrainGpuOutputPage outputPage,
        uint requiredVertices,
        string reason)
    {
        TerrainGpuRegularMesh[] meshes = outputPage.GetMeshes();
        if (meshes.Length == 0)
        {
            outputPage.Release();
            return;
        }

        ulong requiredBytes = checked((ulong)requiredVertices * (ulong)VertexStrideBytes);
        ulong roundedRequiredBytes = requiredBytes <= 1UL
            ? 1UL
            : BitOperations.RoundUpToPowerOf2(requiredBytes);
        if (roundedRequiredBytes == 0)
            roundedRequiredBytes = MaximumOutputPageBytes;

        bool canGrow = outputPage.CapacityBytes < MaximumOutputPageBytes;
        bool splitNow = requiredBytes > MaximumOutputPageBytes;
        ulong nextCapacity = canGrow
            ? Math.Min(
                Math.Max(
                    outputPage.CapacityBytes * 2UL,
                    roundedRequiredBytes),
                MaximumOutputPageBytes)
            : MaximumOutputPageBytes;
        int groupSize = canGrow && !splitNow
            ? meshes.Length
            : Math.Max(1, meshes.Length / 2);

        if (!canGrow && meshes.Length == 1)
        {
            TerrainGpuRegularMesh failed = meshes[0];
            _failedNodes.Enqueue((failed.Node, failed.TransitionMask));
            failed.ReleaseAll();
            TerrainDiagnostics.Gpu(
                $"GPU_TERRAIN_OUTPUT_PAGE_FAILED node={failed.Node} " +
                $"capacity={outputPage.CapacityBytes} reason={reason} fallback=cpu-transvoxel");
            return;
        }

        TerrainDiagnostics.Gpu(
            $"GPU_TERRAIN_OUTPUT_PAGE_RETRY jobs={meshes.Length} " +
            $"oldCapacity={outputPage.CapacityBytes} newCapacity={nextCapacity} " +
            $"groupSize={groupSize} reason={reason}");

        for (int start = 0; start < meshes.Length; start += groupSize)
        {
            TerrainGpuOutputPage replacement = new(
                _arena, nextCapacity, outputPage.SourceTable);
            int end = Math.Min(meshes.Length, start + groupSize);
            for (int i = start; i < end; i++)
            {
                TerrainGpuRegularMesh mesh = meshes[i];
                if (mesh.IsReleased)
                    continue;
                if (mesh.IsRetired)
                {
                    mesh.ReleaseAll();
                    continue;
                }

                mesh.Rehome(replacement);
                _pending.Enqueue(mesh);
            }

            if (replacement.MeshCount == 0)
                replacement.Release();
        }
    }

    /// <summary>
    /// Called only after the matching frame fence has signalled. The CPU reads
    /// two page-level allocator words (used vertices + overflow), never per-node
    /// counts. Every geometry allocation and indirect argument was produced by GPU.
    /// </summary>
    public TerrainGpuMeshCompletion CompleteFrame(int frameIndex)
    {
        FrameSlot slot = _frameSlots[frameIndex];
        int readbackWords = 0;
        foreach (TerrainGpuOutputPage page in slot.OutputPages)
        {
            if (!page.IsReleased &&
                page.MeshCount > 0 &&
                page.ReadbackRecorded &&
                page.ReadbackIndex >= 0)
            {
                readbackWords = Math.Max(
                    readbackWords,
                    page.ReadbackIndex * _countStrideWords + 2);
            }
        }

        bool readbackValid = readbackWords == 0;
        ReadOnlySpan<uint> statusWords = ReadOnlySpan<uint>.Empty;
        if (readbackWords > 0)
        {
            VkResult invalidate = _allocator.InvalidateAllocation(
                slot.CountAllocation,
                ByteSize.Zero,
                ByteSize.Of<uint>(readbackWords));
            if (invalidate == VkResult.Success)
            {
                statusWords = new ReadOnlySpan<uint>(
                    (void*)slot.CountInfo.PMappedData,
                    readbackWords);
                readbackValid = true;
            }
            else
            {
                TerrainDiagnostics.Gpu(
                    $"GPU_TERRAIN_PAGE_STATUS_READBACK_ERROR result={invalidate}");
            }
        }

        long addedVertexBytes = 0;
        int addedVertexCount = 0;
        int addedTriangleCount = 0;

        foreach (TerrainGpuOutputPage page in slot.OutputPages)
        {
            if (page.IsReleased || page.MeshCount == 0 || !page.ReadbackRecorded)
                continue;

            int statusOffset = page.ReadbackIndex * _countStrideWords;
            uint usedVertices = readbackValid ? statusWords[statusOffset] : 0u;
            uint overflow = readbackValid ? statusWords[statusOffset + 1] : 1u;

            if (readbackValid && (overflow & 2u) != 0u)
            {
                FailOutputPageToCpu(
                    page,
                    $"gpu-count-emission-mismatch reserved={usedVertices} capacity={page.CapacityVertices}");
                continue;
            }

            if (readbackValid &&
                overflow == 0 &&
                usedVertices <= page.CapacityVertices)
            {
                if (page.HasCpuCountReference &&
                    usedVertices != (ulong)page.ExpectedVertexCount)
                {
                    FailOutputPageToCpu(
                        page,
                        $"cpu-gpu-count-mismatch expected={page.ExpectedVertexCount} actual={usedVertices}");
                    continue;
                }

                page.MarkReady(usedVertices);
                TerrainGpuRegularMesh[] meshes = page.GetMeshes();
                foreach (TerrainGpuRegularMesh mesh in meshes)
                {
                    if (mesh.IsReleased)
                        continue;
                    if (mesh.IsRetired)
                    {
                        mesh.ReleaseAll();
                        continue;
                    }

                    mesh.CompleteGpuEmission();
                }

                if (page.LiveMeshCount > 0)
                {
                    addedVertexBytes += checked((long)usedVertices * VertexStrideBytes);
                    addedVertexCount += checked((int)usedVertices);
                    addedTriangleCount += checked((int)(usedVertices / 3u));
                }
                TerrainDiagnostics.Gpu(
                    $"GPU_TERRAIN_OUTPUT_PAGE_READY vertices={usedVertices} " +
                    $"bytes={(long)usedVertices * VertexStrideBytes} " +
                    $"capacity={page.CapacityBytes} meshes={page.MeshCount}");
            }
            else
            {
                RetryOutputPage(
                    page,
                    usedVertices,
                    !readbackValid
                        ? "page-status-readback-invalid"
                        : $"allocator-overflow-used={usedVertices}-capacity={page.CapacityVertices}");
            }
        }

        slot.Jobs.Clear();
        slot.OutputPages.Clear();

        foreach (PendingBatch batch in slot.Batches)
            ArrayPool<TerrainGpuRegularMesh>.Shared.Return(batch.Meshes, clearArray: true);
        slot.Batches.Clear();
        foreach (TerrainGpuBufferArena.BufferSlice slice in slot.BatchSlices)
            _arena.Free(slice);
        slot.BatchSlices.Clear();

        foreach (DescriptorPage page in slot.Pages)
        {
            if (page.Sets.Count == 0)
                continue;

            _device.FreeDescriptorSets(page.Pool, CollectionsMarshal.AsSpan(page.Sets));
            page.Sets.Clear();
            page.Used = 0;
        }

        return new TerrainGpuMeshCompletion(
            addedVertexBytes,
            addedVertexCount,
            addedTriangleCount);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        while (_pending.TryDequeue(out TerrainGpuRegularMesh? mesh))
            mesh.ReleaseAll();

        foreach (FrameSlot slot in _frameSlots)
        {
            foreach (TerrainGpuRegularMesh mesh in slot.Jobs)
                mesh.ReleaseAll();
            slot.Jobs.Clear();
            foreach (PendingBatch batch in slot.Batches)
                ArrayPool<TerrainGpuRegularMesh>.Shared.Return(batch.Meshes, clearArray: true);
            slot.Batches.Clear();
            foreach (TerrainGpuBufferArena.BufferSlice slice in slot.BatchSlices)
                _arena.Free(slice);
            slot.BatchSlices.Clear();

            foreach (DescriptorPage page in slot.Pages)
                page.Pool.Dispose();
            slot.Pages.Clear();

            if (!slot.CountBuffer.IsNull())
            {
                _allocator.DestroyBuffer(slot.CountBuffer, slot.CountAllocation);
                slot.CountBuffer = default;
                slot.CountAllocation = default;
                slot.CountInfo = default;
            }
        }

        if (_regularLookupTable.Segment is not null)
            _arena.Free(_regularLookupTable);
        if (_transitionLookupTable.Segment is not null)
            _arena.Free(_transitionLookupTable);
        if (_dummyEditOverridesSlice.Segment is not null)
            _arena.Free(_dummyEditOverridesSlice);
        if (_sourcePageCache is not null)
        {
            _sourcePageCache.Dispose();
            _sourcePageCache = null;
        }

        if (!_pipeline.IsNull())
            _device.DestroyPipeline(_pipeline, null);
        if (!_proceduralSdfPipeline.IsNull())
            _device.DestroyPipeline(_proceduralSdfPipeline, null);
        if (!_regularCountPipeline.IsNull())
            _device.DestroyPipeline(_regularCountPipeline, null);
        if (!_regularPrefixSumPipeline.IsNull())
            _device.DestroyPipeline(_regularPrefixSumPipeline, null);
        if (!_regularFinalizePipeline.IsNull())
            _device.DestroyPipeline(_regularFinalizePipeline, null);
        if (!_pipelineLayout.IsNull())
            _device.DestroyPipelineLayout(_pipelineLayout, null);

        _descriptorSetLayout?.Dispose();
        _descriptorSetLayout = null;
    }

    private VkDescriptorSet AllocateDescriptorSet(FrameSlot slot)
    {
        DescriptorPage? page = slot.Pages.Count == 0
            ? null
            : slot.Pages[^1];

        if (page is null || page.Used >= DescriptorPageSets)
        {
            page = new DescriptorPage(CreateDescriptorPool());
            slot.Pages.Add(page);
        }

        VkDescriptorSet set = _device.AllocateDescriptorSet(
            page.Pool, _descriptorSetLayout!);
        page.Sets.Add(set);
        page.Used++;
        return set;
    }

    private DescriptorPoolEx CreateDescriptorPool()
    {
        Span<VkDescriptorPoolSize> sizes = stackalloc VkDescriptorPoolSize[1]
        {
            new()
            {
                Type = VkDescriptorType.StorageBuffer,
                DescriptorCount = BindingCount * DescriptorPageSets
            }
        };

        DescriptorPoolEx.CreateInfo createInfo = new()
        {
            MaxSets = DescriptorPageSets,
            Flags = VkDescriptorPoolCreateFlags.FreeDescriptorSetBit,
            PoolSizes = sizes
        };
        return _device.CreateDescriptorPool(createInfo, null);
    }

    private void CreateDescriptorLayout()
    {
        Span<VkDescriptorSetLayoutBinding> bindings =
            stackalloc VkDescriptorSetLayoutBinding[BindingCount];

        for (int i = 0; i < bindings.Length; i++)
        {
            bindings[i] = new VkDescriptorSetLayoutBinding
            {
                Binding = i,
                DescriptorType = VkDescriptorType.StorageBuffer,
                DescriptorCount = 1,
                StageFlags = VkShaderStageFlags.ComputeBit
            };
        }

        DescriptorSetLayoutEx.CreateInfo createInfo = new()
        {
            Bindings = bindings
        };
        _descriptorSetLayout = _device.CreateDescriptorSetLayout(createInfo, null);
    }

    private void CreatePipelineLayout()
    {
        Span<VkDescriptorSetLayout> layouts = stackalloc VkDescriptorSetLayout[1]
        {
            _descriptorSetLayout!.Handle
        };
        Span<VkPushConstantRange> pushConstants = stackalloc VkPushConstantRange[1]
        {
            new()
            {
                StageFlags = VkShaderStageFlags.ComputeBit,
                Offset = (ByteSize32)0,
                Size = (ByteSize32)PushConstantBytes
            }
        };

        _pipelineLayout = _device.CreatePipelineLayout(layouts, pushConstants, null);
    }

    private void CreatePipeline()
    {
        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();
        using var spirv = compiler.Compile(
            TerrainGpuBatchEmitShader.Source,
            ShaderKind.ComputeShader,
            "terrain-transvoxel-batch-emit"u8,
            "main"u8,
            options);

        VkShaderModule shaderModule = ShaderModuleExtensions.FromSpirv(
            _device,
            new ReadOnlySpan<byte>(spirv.GetBytes(), (int)spirv.GetLength()),
            null);
        try
        {
            _pipeline = _device.CreateComputePipeline(
                VkPipelineCache.NullHandle,
                new VkComputePipelineCreateInfo
                {
                    Stage = Presets.ShaderStage.Compute(shaderModule),
                    Layout = _pipelineLayout,
                    BasePipelineIndex = -1
                },
                null);
        }
        finally
        {
            _device.DestroyShaderModule(shaderModule, null);
        }

    }

    private void CreateCountSupport()
    {
        CreateRegularCountPipeline();
        CreateBatchPrefixSumPipeline();
        CreateRegularFinalizePipeline();
        foreach (FrameSlot slot in _frameSlots)
            CreateCountReadbackBuffer(slot);
    }

    private void CreateProceduralSdfSupport()
    {
        try
        {
            CreateProceduralSdfPipeline();
            _proceduralSdfAvailable = true;
            TerrainDiagnostics.Gpu(
                "GPU_PROCEDURAL_SDF_PIPELINE ready; regular GPU count pipeline remains active");
        }
        catch (Exception exception)
        {
            if (!_proceduralSdfPipeline.IsNull())
                _device.DestroyPipeline(_proceduralSdfPipeline, null);
            _proceduralSdfPipeline = default;
            // The regular-cell count pipeline is independent of SDF generation.
            // Keep it alive so uploaded CPU source samples still mesh on the GPU.
            _proceduralSdfAvailable = false;
            TerrainGpuSourceSampleBlock.DisableProceduralSdf();

            TerrainDiagnostics.Gpu(
                $"GPU_PROCEDURAL_SDF_DISABLED reason=initialization-failed " +
                $"type={exception.GetType().Name} message={exception.Message}");
        }
    }

    private void CreateCountReadbackBuffer(FrameSlot slot)
    {
        ByteSize size = ByteSize.Of<uint>(MaximumBatchesPerFrame * _countStrideWords);
        VkResult result = _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = size,
                Usage = VkBufferUsageFlags.TransferDstBit
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags =
                    VmaAllocationCreateFlags.HostAccessRandomBit |
                    VmaAllocationCreateFlags.MappedBit
            },
            out slot.CountBuffer,
            out slot.CountAllocation,
            out slot.CountInfo);

        if (result != VkResult.Success)
            throw new InvalidOperationException(
                $"VMA GPU terrain count buffer allocation failed: {result}.");
        if (slot.CountInfo.PMappedData.IsNull())
        {
            _allocator.DestroyBuffer(slot.CountBuffer, slot.CountAllocation);
            slot.CountBuffer = default;
            slot.CountAllocation = default;
            slot.CountInfo = default;
            throw new InvalidOperationException(
                "VMA returned a non-mapped GPU terrain count buffer.");
        }
    }

    private void CreateRegularCountPipeline()
    {
        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();
        using var spirv = compiler.Compile(
            TerrainGpuProceduralCountShader.Source,
            ShaderKind.ComputeShader,
            "terrain-procedural-count"u8,
            "main"u8,
            options);

        VkShaderModule shaderModule = ShaderModuleExtensions.FromSpirv(
            _device,
            new ReadOnlySpan<byte>(spirv.GetBytes(), (int)spirv.GetLength()),
            null);
        try
        {
            _regularCountPipeline = _device.CreateComputePipeline(
                VkPipelineCache.NullHandle,
                new VkComputePipelineCreateInfo
                {
                    Stage = Presets.ShaderStage.Compute(shaderModule),
                    Layout = _pipelineLayout,
                    BasePipelineIndex = -1
                },
                null);
        }
        finally
        {
            _device.DestroyShaderModule(shaderModule, null);
        }
    }

    private void CreateBatchPrefixSumPipeline()
    {
        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();
        using var spirv = compiler.Compile(
            TerrainGpuBatchPrefixSumShader.Source,
            ShaderKind.ComputeShader,
            "terrain-batch-prefix-sum"u8,
            "main"u8,
            options);

        VkShaderModule shaderModule = ShaderModuleExtensions.FromSpirv(
            _device,
            new ReadOnlySpan<byte>(spirv.GetBytes(), (int)spirv.GetLength()),
            null);
        try
        {
            _regularPrefixSumPipeline = _device.CreateComputePipeline(
                VkPipelineCache.NullHandle,
                new VkComputePipelineCreateInfo
                {
                    Stage = Presets.ShaderStage.Compute(shaderModule),
                    Layout = _pipelineLayout,
                    BasePipelineIndex = -1
                },
                null);
        }
        finally
        {
            _device.DestroyShaderModule(shaderModule, null);
        }
    }

    private void CreateRegularFinalizePipeline()
    {
        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();
        using var spirv = compiler.Compile(
            FinalizeDrawShader,
            ShaderKind.ComputeShader,
            "terrain-regular-page-finalize"u8,
            "main"u8,
            options);

        VkShaderModule shaderModule = ShaderModuleExtensions.FromSpirv(
            _device,
            new ReadOnlySpan<byte>(spirv.GetBytes(), (int)spirv.GetLength()),
            null);
        try
        {
            _regularFinalizePipeline = _device.CreateComputePipeline(
                VkPipelineCache.NullHandle,
                new VkComputePipelineCreateInfo
                {
                    Stage = Presets.ShaderStage.Compute(shaderModule),
                    Layout = _pipelineLayout,
                    BasePipelineIndex = -1
                },
                null);
        }
        finally
        {
            _device.DestroyShaderModule(shaderModule, null);
        }
    }

    private void CreateProceduralSdfPipeline()
    {
        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();
        using var spirv = compiler.Compile(
            TerrainGpuProceduralSdfShader.Source,
            ShaderKind.ComputeShader,
            "terrain-procedural-sdf"u8,
            "main"u8,
            options);

        VkShaderModule shaderModule = ShaderModuleExtensions.FromSpirv(
            _device,
            new ReadOnlySpan<byte>(spirv.GetBytes(), (int)spirv.GetLength()),
            null);
        try
        {
            _proceduralSdfPipeline = _device.CreateComputePipeline(
                VkPipelineCache.NullHandle,
                new VkComputePipelineCreateInfo
                {
                    Stage = Presets.ShaderStage.Compute(shaderModule),
                    Layout = _pipelineLayout,
                    BasePipelineIndex = -1
                },
                null);
        }
        finally
        {
            _device.DestroyShaderModule(shaderModule, null);
        }
    }

    private void UpdateBatchDescriptorSet(
        VkDescriptorSet descriptorSet,
        TerrainGpuOutputPage page,
        TerrainGpuSourcePageCache.SourceTable? sourceTable,
        TerrainGpuBufferArena.BufferSlice samples,
        TerrainGpuBufferArena.BufferSlice jobs,
        TerrainGpuBufferArena.BufferSlice nodes)
    {
        Span<VkDescriptorBufferInfo> buffers =
            stackalloc VkDescriptorBufferInfo[BindingCount]
            {
                ToDescriptor(samples),
                ToDescriptor(_regularLookupTable),
                ToDescriptor(page.VertexSlice),
                ToDescriptor(_dummyEditOverridesSlice),
                ToDescriptor(jobs),
                ToDescriptor(sourceTable is not null ? sourceTable.PageTableSlice : _dummyEditOverridesSlice),
                ToDescriptor(page.AllocatorSlice),
                ToDescriptor(_transitionLookupTable),
                ToDescriptor(_sourcePageCache is not null &&
                    _sourcePageCache.PageStorage.Segment is not null
                        ? _sourcePageCache.PageStorage
                        : _dummyEditOverridesSlice),
                ToDescriptor(nodes)
            };

        Span<VkWriteDescriptorSet> writes = stackalloc VkWriteDescriptorSet[BindingCount];
        fixed (VkDescriptorBufferInfo* bufferInfoPointer = buffers)
        {
            for (int i = 0; i < writes.Length; i++)
            {
                writes[i] = new VkWriteDescriptorSet
                {
                    DstSet = descriptorSet,
                    DstBinding = i,
                    DescriptorCount = 1,
                    DescriptorType = VkDescriptorType.StorageBuffer,
                    BufferInfo = bufferInfoPointer + i
                };
            }
            _device.UpdateDescriptorSets(writes, []);
        }
    }

        private static void BuildTransitionTables(out uint[] lookup)
    {
        const int headerWords = 4;
        const int faceCaseCount = 512;
        const int cellDataStride = 37;

        int vertexStride = 0;
        foreach (int[] caseVertices in TerrainLodDataTables.TransitionVertexData)
            vertexStride = Math.Max(vertexStride, caseVertices.Length);
        if (vertexStride == 0)
            throw new InvalidOperationException("Transvoxel transition vertex table is empty.");

        int classOffset = headerWords;
        int cellDataOffset = checked(classOffset + faceCaseCount);
        int vertexDataOffset = checked(
            cellDataOffset + TerrainLodDataTables.TransitionCellDataTable.Length * cellDataStride);
        lookup = new uint[checked(
            vertexDataOffset + faceCaseCount * vertexStride)];

        lookup[0] = faceCaseCount;
        lookup[1] = checked((uint)TerrainLodDataTables.TransitionCellDataTable.Length);
        lookup[2] = checked((uint)vertexStride);
        lookup[3] = checked((uint)classOffset);
        for (int i = 0; i < faceCaseCount; i++)
            lookup[classOffset + i] =
                unchecked((uint)TerrainLodDataTables.TransitionCellClass[i]);

        TerrainLodDataTables.TransitionCellData[] cellData =
            TerrainLodDataTables.TransitionCellDataTable;
        for (int i = 0; i < cellData.Length; i++)
        {
            TerrainLodDataTables.TransitionCellData source = cellData[i];
            int offset = cellDataOffset + i * cellDataStride;
            lookup[offset] = checked((uint)(
                (source.GetVertexCount() << 4) | source.GetTriangleCount()));
            for (int v = 0; v < source.VertexIndex.Length; v++)
                lookup[offset + 1 + v] = checked((uint)source.VertexIndex[v]);
        }

        for (int caseCode = 0; caseCode < faceCaseCount; caseCode++)
        {
            int[] source = TerrainLodDataTables.TransitionVertexData[caseCode];
            if (source.Length > vertexStride)
                throw new InvalidOperationException(
                    $"Transition case {caseCode} exceeds its packed vertex-data stride.");
            int offset = vertexDataOffset + caseCode * vertexStride;
            for (int v = 0; v < source.Length; v++)
                lookup[offset + v] = checked((uint)source[v]);
        }
    }

    private static VkDescriptorBufferInfo ToDescriptor(
        TerrainGpuBufferArena.BufferSlice slice) =>
        new()
        {
            Buffer = slice.Buffer,
            Offset = slice.Offset64,
            Range = new ByteSize64((ulong)slice.DataSize.Bytes)
        };

    private static void BuildRegularTables(
        out uint[] classes,
        out uint[] cellData,
        out uint[] vertexData,
        out int maxTriangles)
    {
        classes = new uint[TransvoxelDataTables.regularCellClass.Length];
        if (classes.Length != 256 || TransvoxelDataTables.regularCellData.Length != 16)
            throw new InvalidOperationException("Unexpected Transvoxel regular lookup-table dimensions.");
        for (int i = 0; i < classes.Length; i++)
            classes[i] = checked((uint)TransvoxelDataTables.regularCellClass[i]);

        cellData = new uint[TransvoxelDataTables.regularCellData.Length * 16];
        maxTriangles = 0;
        for (int i = 0; i < TransvoxelDataTables.regularCellData.Length; i++)
        {
            TransvoxelDataTables.RegularCellData source =
                TransvoxelDataTables.regularCellData[i];
            int offset = i * 16;
            cellData[offset] = checked((uint)source.geometryCounts);
            maxTriangles = Math.Max(maxTriangles, source.GetTriangleCount());

            for (int v = 0; v < 15; v++)
                cellData[offset + 1 + v] = checked((uint)source.vertexIndex[v]);
        }

        vertexData = new uint[256 * 12];
        for (int caseCode = 0; caseCode < 256; caseCode++)
        {
            int[] source = TransvoxelDataTables.regularVertexData[caseCode];
            if (source.Length > 12)
                throw new InvalidOperationException(
                    $"Transvoxel regular case {caseCode} uses {source.Length} vertices; GPU table capacity is 12.");

            int offset = caseCode * 12;
            for (int v = 0; v < source.Length; v++)
                vertexData[offset + v] = checked((uint)source[v]);
        }

        if (maxTriangles is < 1 or > MaxRegularTrianglesPerCell)
            throw new InvalidOperationException(
                $"Unsupported Transvoxel regular triangle bound: {maxTriangles}.");
    }

    private static ReadOnlySpan<byte> FinalizeDrawShader =>
        """
        #version 450
        layout(local_size_x = 1, local_size_y = 1, local_size_z = 1) in;

        struct BatchJob
        {
            uint activeCellCount; uint triangleCount; uint outputVertexOffset;
            uint status; uint emittedVertexCount;
        };
        layout(set = 0, binding = 4, std430) readonly buffer BatchJobs { BatchJob jobs[]; };

        layout(set = 0, binding = 6, std430) buffer OutputAllocator
        {
            uint nextVertex; uint overflow;
            uint drawVertexCount0; uint drawInstanceCount0;
            uint drawFirstVertex0; uint drawFirstInstance0;
            uint drawVertexCount1; uint drawInstanceCount1;
            uint drawFirstVertex1; uint drawFirstInstance1;
        } allocator;

        layout(push_constant) uniform FinalizePush { uint jobCount; } params;

        void main()
        {
            if (allocator.overflow == 0u)
            {
                for (uint i = 0u; i < params.jobCount; i++)
                {
                    if (jobs[i].emittedVertexCount != jobs[i].triangleCount * 3u)
                    {
                        allocator.overflow |= 2u;
                        break;
                    }
                }
            }
            uint vertexCount = allocator.overflow == 0u ? allocator.nextVertex : 0u;
            allocator.drawVertexCount0 = vertexCount;
            allocator.drawInstanceCount0 = 1u;
            allocator.drawFirstVertex0 = 0u;
            allocator.drawFirstInstance0 = 0u;
            allocator.drawVertexCount1 = vertexCount;
            allocator.drawInstanceCount1 = 1u;
            allocator.drawFirstVertex1 = 0u;
            allocator.drawFirstInstance1 = 0u;
        }
        """u8;


}

internal readonly record struct TerrainGpuMeshCompletion(
    long VertexBytes,
    int VertexCount,
    int TriangleCount);

internal sealed class TerrainGpuOutputPage
{
    private readonly TerrainGpuBufferArena _arena;
    private readonly List<TerrainGpuRegularMesh> _meshes = new(TerrainGpuBatchMesher.MaximumMeshesPerOutputPage);
    private int _nextMeshIndex;
    private int _liveMeshCount;
    private int _proceduralSdfJobCount;
    private bool _allMeshesHaveCpuReference = true;
    private long _expectedVertexCount;
    private int _released;

    public TerrainGpuBufferArena.BufferSlice VertexSlice { get; }
    public TerrainGpuBufferArena.BufferSlice AllocatorSlice { get; }
    public TerrainGpuSourcePageCache.SourceTable? SourceTable { get; }
    public long LastUsedSerial0 { get; private set; }
    public long LastUsedSerial1 { get; private set; }
    public ByteSize64 DrawIndirectOffset(int frameIndex) => new(
        checked((ulong)AllocatorSlice.Offset.Bytes +
            sizeof(uint) * (2UL + (ulong)frameIndex * 4UL)));
    // Each frame slot owns an independent indirect command and page mask. A slot
    // is rewritten only after its fence has completed.
    public uint ActiveMeshMask0 { get; set; }
    public uint ActiveMeshMask1 { get; set; }
    public ulong CapacityBytes { get; }
    public uint CapacityVertices => checked(
        (uint)(CapacityBytes / (ulong)TerrainGpuBatchMesher.VertexStrideBytes));
    public int MeshCount => _meshes.Count;
    public bool IsFull => _nextMeshIndex >= TerrainGpuBatchMesher.MaximumMeshesPerOutputPage;
    public VkDescriptorSet LastDescriptorSet { get; set; }
    public int LiveMeshCount => _liveMeshCount;
    public int ProceduralSdfJobCount => _proceduralSdfJobCount;
    public bool HasCpuCountReference => _allMeshesHaveCpuReference && _meshes.Count > 0;
    public long ExpectedVertexCount => _expectedVertexCount;
    public int RecordedJobs { get; set; }
    public int ReadbackIndex { get; set; } = -1;
    public bool IsSealed { get; private set; }
    public bool AllocatorInitialized { get; set; }
    public bool ReadbackRecorded { get; set; }
    public bool IsReady { get; private set; }
    public uint UsedVertices { get; private set; }
    public long UsedBytes => checked(
        (long)UsedVertices * TerrainGpuBatchMesher.VertexStrideBytes);
    public bool IsReleased => Volatile.Read(ref _released) != 0;

    public TerrainGpuOutputPage(
        TerrainGpuBufferArena arena,
        ulong capacityBytes,
        TerrainGpuSourcePageCache.SourceTable? sourceTable)
    {
        _arena = arena;
        CapacityBytes = capacityBytes;
        SourceTable = sourceTable;
        VertexSlice = _arena.AllocateStorage(ByteSize.Of((nuint)capacityBytes));
        try
        {
            AllocatorSlice = _arena.AllocateStorage(ByteSize.Of<uint>(10));
        }
        catch
        {
            _arena.Free(VertexSlice);
            throw;
        }
    }

    public int Add(TerrainGpuRegularMesh mesh)
    {
        ObjectDisposedException.ThrowIf(IsReleased, this);
        if (IsFull)
            throw new InvalidOperationException("GPU output page exhausted its stable mesh slots.");

        if (!ReferenceEquals(mesh.SourceTable, SourceTable))
            throw new InvalidOperationException(
                "A GPU output page cannot mix different immutable source-page tables.");
        int meshIndex = _nextMeshIndex++;
        _meshes.Add(mesh);
        mesh.SetPageMeshIndex(meshIndex);
        _liveMeshCount++;
        if (mesh.EvaluateProceduralSdfOnGpu)
            _proceduralSdfJobCount++;
        if (mesh.HasCpuCountReference)
            _expectedVertexCount += (long)mesh.ExpectedTriangleCount * 3L;
        else
            _allMeshesHaveCpuReference = false;
        return meshIndex;
    }

    public bool MarkMeshRetired()
    {
        if (_liveMeshCount <= 0)
            return false;

        _liveMeshCount--;
        return _liveMeshCount == 0 && IsReady;
    }

    public void Remove(TerrainGpuRegularMesh mesh)
    {
        if (!_meshes.Remove(mesh))
            return;
        if (mesh.EvaluateProceduralSdfOnGpu && _proceduralSdfJobCount > 0)
            _proceduralSdfJobCount--;
        if (mesh.HasCpuCountReference)
            _expectedVertexCount -= (long)mesh.ExpectedTriangleCount * 3L;
        if (!mesh.IsRetired && _liveMeshCount > 0)
            _liveMeshCount--;
        if (_meshes.Count == 0)
            Release();
    }

    public TerrainGpuRegularMesh[] GetMeshes() => _meshes.ToArray();

    public void CopyMeshesTo(Span<TerrainGpuRegularMesh> destination)
    {
        if (destination.Length < _meshes.Count)
            throw new ArgumentException("Destination is smaller than the output page mesh list.", nameof(destination));
        CollectionsMarshal.AsSpan(_meshes).CopyTo(destination);
    }

    public void Seal() => IsSealed = true;

    public void MarkUsed(int frameIndex, long serial)
    {
        if (frameIndex == 0)
            LastUsedSerial0 = serial;
        else
            LastUsedSerial1 = serial;
    }

    public void MarkReady(uint usedVertices)
    {
        UsedVertices = usedVertices;
        IsReady = true;
    }

    public void Release()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0)
            return;

        _arena.Free(VertexSlice);
        _arena.Free(AllocatorSlice);
        _meshes.Clear();
    }
}

internal sealed class TerrainGpuRegularMesh
{
    private readonly TerrainGpuBufferArena _arena;
    private TerrainGpuOutputPage _outputPage;
    private int _inputsReleased;
    private int _released;
    private int _gpuEmissionCompleted;
    private readonly bool _ownsNodeSlice;
    private readonly TerrainGpuSourcePageCache? _sourcePageCache;
    private readonly uint[]? _sourcePageSlots;
    private readonly int _sourcePageSlotCount;
    private uint[]? _packedSamples;

    public uint[]? PackedSamples => _packedSamples;
    public int PackedSampleWordCount { get; }
    public int SourcePageSlotCount => _sourcePageSlotCount;
    public long SourceVersion { get; }
    public TerrainGpuBufferArena.BufferSlice SamplesSlice { get; }
    public TerrainGpuBufferArena.BufferSlice NodeSlice { get; }
    public TerrainGpuSourcePageCache.SourceTable? SourceTable { get; }
    public TerrainGpuBufferArena.BufferSlice MetadataSlice { get; private set; }
    public TerrainGpuBufferArena.BufferSlice IndirectSlice { get; private set; }
    public TerrainGpuBufferArena.BufferSlice VertexSlice => _outputPage.VertexSlice;
    public TerrainGpuOutputPage OutputPage => _outputPage;
    public bool HasEditOverrides => _sourcePageSlotCount > 0;
    public int VertexCapacity => 0;
    public int TriangleCount => 0;
    public bool GpuCountCompleted => Volatile.Read(ref _gpuEmissionCompleted) != 0;
    public bool IsEmpty => false;
    public bool IsReady =>
        !IsReleased &&
        GpuCountCompleted &&
        _outputPage.IsReady &&
        !_outputPage.IsReleased;
    public bool NeedsGpuSdf => EvaluateProceduralSdfOnGpu && !GpuCountCompleted;
    public int ExpectedTriangleCount { get; }
    public bool HasCpuCountReference { get; }
    public int PageMeshIndex { get; private set; }
    public TerrainLodNodeKey Node { get; }
    public int ChunkCells { get; }
    public int PointsPerAxis { get; }
    public int MinVoxelX { get; }
    public int MinVoxelY { get; }
    public int MinVoxelZ { get; }
    public int LodStep { get; }
    public Vector3 OriginMeters { get; }
    public float SampleSpacingMeters { get; }
    public float WidthMeters { get; }
    public float DepthMeters { get; }
    public bool EvaluateProceduralSdfOnGpu { get; }
    public int WidthSamples { get; }
    public int HeightSamples { get; }
    public int DepthSamples { get; }
    public byte TransitionMask { get; }
    public ulong GeometryHash { get; }
    public Vector3 BoundsMin { get; }
    public Vector3 BoundsMax { get; }
    public bool IsRetired { get; private set; }
    public bool IsReleased => Volatile.Read(ref _released) != 0;
    public long LastUsedSerial0 { get; private set; }
    public long LastUsedSerial1 { get; private set; }

    public TerrainGpuRegularMesh(
        TerrainGpuBufferArena arena,
        TerrainGpuOutputPage outputPage,
        TerrainGpuBufferArena.BufferSlice samplesSlice,
        TerrainGpuBufferArena.BufferSlice nodeSlice,
        bool ownsNodeSlice,
        TerrainGpuSourcePageCache? sourcePageCache,
        TerrainGpuSourcePageCache.SourceTable? sourceTable,
        uint[]? sourcePageSlots,
        int sourcePageSlotCount,
        TerrainGpuBufferArena.BufferSlice metadataSlice,
        TerrainGpuBufferArena.BufferSlice indirectSlice,
        int expectedTriangleCount,
        bool hasCpuCountReference,
        TerrainLodNodeKey node,
        int chunkCells,
        int pointsPerAxis,
        int minVoxelX,
        int minVoxelY,
        int minVoxelZ,
        int lodStep,
        Vector3 originMeters,
        float sampleSpacingMeters,
        float widthMeters,
        float depthMeters,
        bool evaluateProceduralSdfOnGpu,
        int widthSamples,
        int heightSamples,
        int depthSamples,
        byte transitionMask,
        ulong geometryHash,
        Vector3 boundsMin,
        Vector3 boundsMax,
        uint[]? packedSamples,
        int packedSampleWordCount,
        long sourceVersion)
    {
        _arena = arena;
        _outputPage = outputPage;
        PageMeshIndex = -1;
        SamplesSlice = samplesSlice;
        NodeSlice = nodeSlice;
        _ownsNodeSlice = ownsNodeSlice;
        _sourcePageCache = sourcePageCache;
        SourceTable = sourceTable;
        _sourcePageSlots = sourcePageSlots;
        _sourcePageSlotCount = sourcePageSlotCount;
        _packedSamples = packedSamples;
        PackedSampleWordCount = packedSampleWordCount;
        SourceVersion = sourceVersion;
        MetadataSlice = metadataSlice;
        IndirectSlice = indirectSlice;
        ExpectedTriangleCount = expectedTriangleCount;
        HasCpuCountReference = hasCpuCountReference;
        Node = node;
        ChunkCells = chunkCells;
        PointsPerAxis = pointsPerAxis;
        MinVoxelX = minVoxelX;
        MinVoxelY = minVoxelY;
        MinVoxelZ = minVoxelZ;
        LodStep = lodStep;
        OriginMeters = originMeters;
        SampleSpacingMeters = sampleSpacingMeters;
        WidthMeters = widthMeters;
        DepthMeters = depthMeters;
        EvaluateProceduralSdfOnGpu = evaluateProceduralSdfOnGpu;
        WidthSamples = widthSamples;
        HeightSamples = heightSamples;
        DepthSamples = depthSamples;
        TransitionMask = transitionMask;
        GeometryHash = geometryHash;
        BoundsMin = boundsMin;
        BoundsMax = boundsMax;
    }

    public void SetPageMeshIndex(int index)
    {
        if ((uint)index >= 32u)
            throw new ArgumentOutOfRangeException(nameof(index));
        PageMeshIndex = index;
    }

    public void Rehome(TerrainGpuOutputPage newOutputPage)
    {
        ObjectDisposedException.ThrowIf(IsReleased, this);
        ArgumentNullException.ThrowIfNull(newOutputPage);
        TerrainGpuOutputPage oldPage = _outputPage;
        _outputPage = newOutputPage;
        newOutputPage.Add(this);
        oldPage.Remove(this);
        _gpuEmissionCompleted = 0;
    }

    public void CompleteGpuEmission()
    {
        if (IsReleased || IsRetired)
            return;
        Volatile.Write(ref _gpuEmissionCompleted, 1);
        ReleaseInputs();
    }

    public bool Retire()
    {
        if (IsRetired || IsReleased)
            return false;

        IsRetired = true;
        return _outputPage.MarkMeshRetired();
    }

    public void MarkComputeUsed(int frameIndex, long serial)
    {
        if (frameIndex == 0)
            LastUsedSerial0 = serial;
        else
            LastUsedSerial1 = serial;
        _outputPage.MarkUsed(frameIndex, serial);
    }

    public void ReleaseInputs()
    {
        if (Interlocked.Exchange(ref _inputsReleased, 1) != 0)
            return;

        if (SamplesSlice.Segment is not null)
            _arena.FreeAfterUploads(SamplesSlice);
        if (_ownsNodeSlice && NodeSlice.Segment is not null)
            _arena.FreeAfterUploads(NodeSlice);
        uint[]? packedSamples = Interlocked.Exchange(ref _packedSamples, null);
        if (packedSamples is not null)
            ArrayPool<uint>.Shared.Return(packedSamples, clearArray: false);
        _sourcePageCache?.ReleasePageReferences(
            _sourcePageSlots, _sourcePageSlotCount);
        _sourcePageCache?.ReleaseSourceTable(SourceTable);
    }

    public void ReleaseAll()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0)
            return;

        ReleaseInputs();
        _arena.Free(MetadataSlice);
        _arena.Free(IndirectSlice);
        _outputPage.Remove(this);
    }
}
