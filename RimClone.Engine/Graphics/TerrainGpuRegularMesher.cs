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
/// GPU Transvoxel extraction for regular cells and transition faces.
/// Eligible nodes evaluate procedural SDF and padded face stencils on the GPU,
/// apply sparse immutable edit-page overrides, count topology, allocate output-page
/// ranges and emit vertices/indirect commands without per-node CPU readback.
/// CPU remains the world/edit authority and owns high-level LOD publication.
/// </summary>
internal sealed unsafe class TerrainGpuRegularMesher : IDisposable
{
    private const int BindingCount = 10;
    private const int WorkgroupSize = 64;
    private const int MaximumJobsPerFrame = 256;
    internal const int MaximumMeshesPerOutputPage = 8;
    // GPU count/allocation no longer waits on CPU. Allow four page transactions
    // per frame while preserving the bounded per-page and per-frame job queues.
    private const int MaximumProceduralSdfJobsPerFrame = 32;
    private const ulong InitialOutputPageBytes = 256UL * 1024UL;
    private const ulong MaximumOutputPageBytes = 64UL * 1024UL * 1024UL;
    private const int DescriptorPageSets = 256;
    private const int CountReadbackBytes = sizeof(uint) * 2;
    private const int MaxRegularTrianglesPerCell = 5;
    internal const int VertexStrideBytes = 32;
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
        public readonly List<TerrainGpuOutputPage> OutputPages = new(4);
        public VkBuffer CountBuffer;
        public VmaAllocation CountAllocation;
        public VmaAllocationInfo CountInfo;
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
    private VkPipeline _regularAllocationPipeline;
    private VkPipeline _regularFinalizePipeline;
    private TerrainGpuBufferArena.BufferSlice _regularLookupTable;
    private TerrainGpuBufferArena.BufferSlice _transitionLookupTable;
    private TerrainGpuBufferArena.BufferSlice _dummyEditOverridesSlice;
    private TerrainGpuSourcePageCache? _sourcePageCache;
    private bool _proceduralSdfAvailable;
    private bool _disposed;

    public TerrainGpuRegularMesher(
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

        TerrainGpuBufferArena.BufferSlice sampleSlice = default;
        TerrainGpuBufferArena.BufferSlice nodeSlice = default;
        TerrainGpuBufferArena.BufferSlice indirectSlice = default;
        TerrainGpuBufferArena.BufferSlice metadataSlice = default;
        bool ownsNodeSlice = false;
        TerrainGpuSourcePageCache.SourceTable? sourceTable = null;
        uint[]? sourcePageSlots = null;
        int sourcePageSlotCount = 0;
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
            if (deferOutput)
            {
                sampleSlice = _arena.AllocateStorage(ByteSize.Of<uint>(packedWordCount));

                if (_sourcePageCache is not null)
                {
                    if (samples.Source is TerrainTileSnapshot source)
                    {
                        sourceTable = _sourcePageCache.AcquireSourceTable(source);
                        _sourcePageCache.AcquireNodePages(
                            sourceTable,
                            source,
                            samples.PointsPerAxis,
                            samples.MinVoxelX,
                            samples.MinVoxelY,
                            samples.MinVoxelZ,
                            samples.LodStep,
                            out sourcePageSlots,
                            out sourcePageSlotCount);
                    }

                    nodeSlice = _sourcePageCache.UploadNodeRecord(
                        samples, sourceTable, sourcePageSlotCount);
                    ownsNodeSlice = true;
                }
            }
            else
            {
                ReadOnlySpan<float> sourceSamples = samples.Samples;
                ReadOnlySpan<uint> sourceMaterials = samples.MaterialFlags;
                uint[] packedSource = ArrayPool<uint>.Shared.Rent(packedWordCount);
                try
                {
                    for (int i = 0; i < samples.SampleCount; i++)
                    {
                        packedSource[i * 2] = BitConverter.SingleToUInt32Bits(sourceSamples[i]);
                        packedSource[i * 2 + 1] = sourceMaterials[i];
                    }

                    if (faceWordCount > 0)
                    {
                        ReadOnlySpan<uint> faceSamples = samples.FaceSamples;
                        if (faceSamples.Length != faceWordCount)
                            throw new InvalidOperationException(
                                $"GPU transition face payload has {faceSamples.Length} words; expected {faceWordCount}.");
                        faceSamples.CopyTo(packedSource.AsSpan(mainWordCount, faceWordCount));
                    }

                    sampleSlice = _arena.UploadStorage<uint>(packedSource.AsSpan(0, packedWordCount));
                }
                finally
                {
                    ArrayPool<uint>.Shared.Return(packedSource, clearArray: false);
                }
            }

            outputPage = GetWritableOutputPage();
            metadataSlice = _arena.AllocateStorage(ByteSize.Of<uint>(4));
            // Keep the two internal allocator words after the standard four-word
            // VkDrawIndirectCommand. The shader writes all six words.
            indirectSlice = _arena.AllocateStorage(ByteSize.Of<uint>(6));

            createdMesh = new TerrainGpuRegularMesh(
                _arena,
                outputPage,
                sampleSlice,
                nodeSlice,
                ownsNodeSlice,
                _sourcePageCache,
                sourceTable,
                sourcePageSlots,
                sourcePageSlotCount,
                metadataSlice,
                indirectSlice,
                samples.RequiredTriangleCount,
                samples.HasCpuCountReference,
                samples.Node,
                samples.ChunkCells,
                samples.PointsPerAxis,
                samples.MinVoxelX,
                samples.MinVoxelY,
                samples.MinVoxelZ,
                samples.LodStep,
                samples.OriginMeters,
                samples.SampleSpacingMeters,
                samples.WidthMeters,
                samples.DepthMeters,
                deferOutput,
                samples.WidthSamples,
                samples.HeightSamples,
                samples.DepthSamples,
                samples.TransitionMask,
                samples.GeometryHash,
                samples.BoundsMin,
                samples.BoundsMax);

            // The mesh now owns its source-table lease and node record.
            sourceTable = null;
            sourcePageSlots = null;
            sourcePageSlotCount = 0;
            ownsNodeSlice = false;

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
            {
                createdMesh.ReleaseAll();
            }
            else
            {
                if (indirectSlice.Segment is not null)
                    _arena.Free(indirectSlice);
                if (metadataSlice.Segment is not null)
                    _arena.Free(metadataSlice);
                if (ownsNodeSlice && nodeSlice.Segment is not null)
                    _arena.FreeAfterUploads(nodeSlice);
                if (sourcePageSlots is not null)
                    _sourcePageCache?.ReleasePageReferences(
                        sourcePageSlots, sourcePageSlotCount);
                if (sourceTable is not null)
                    _sourcePageCache?.ReleaseSourceTable(sourceTable);
                if (sampleSlice.Segment is not null)
                    _arena.FreeAfterUploads(sampleSlice);
            }

            if (outputPage is not null && outputPage.MeshCount == 0)
                outputPage.Release();
            samples.Dispose();
            throw;
        }
    }

    private TerrainGpuOutputPage GetWritableOutputPage()
    {
        if (_enqueuePage is null ||
            _enqueuePage.IsReleased ||
            _enqueuePage.IsSealed ||
            _enqueuePage.IsFull)
        {
            _enqueuePage = new TerrainGpuOutputPage(_arena, InitialOutputPageBytes);
        }

        return _enqueuePage;
    }

    /// <summary>
    /// Runs the complete regular-cell transaction on the GPU:
    /// SDF -> topology count -> page allocation -> vertex emission.
    /// Only one page-level allocator status is copied back after the frame fence.
    /// No per-node geometry count or allocation decision returns to the CPU.
    /// </summary>
    public int RecordNext(CommandBuffer commandBuffer, int frameIndex, long frameSerial)
    {
        if (_disposed || _pending.IsEmpty)
            return 0;

        FrameSlot slot = _frameSlots[frameIndex];
        int dispatched = 0;
        int proceduralSdfDispatched = 0;
        bool initializedStatusBuffer = false;

        while (slot.Jobs.Count < MaximumJobsPerFrame &&
               _pending.TryPeek(out TerrainGpuRegularMesh? nextMesh))
        {
            if (nextMesh.IsReleased)
            {
                TerrainGpuOutputPage releasedPage = nextMesh.OutputPage;
                _pending.TryDequeue(out _);
                TryFinalizePageAfterDiscard(commandBuffer, slot, releasedPage);
                continue;
            }

            if (nextMesh.IsRetired)
            {
                TerrainGpuOutputPage retiredPage = nextMesh.OutputPage;
                _pending.TryDequeue(out TerrainGpuRegularMesh? retiredMesh);
                retiredMesh?.ReleaseAll();
                TryFinalizePageAfterDiscard(commandBuffer, slot, retiredPage);
                continue;
            }

            TerrainGpuOutputPage outputPage = nextMesh.OutputPage;
            if (!outputPage.IsSealed &&
                (slot.Jobs.Count + outputPage.MeshCount > MaximumJobsPerFrame ||
                 proceduralSdfDispatched + outputPage.ProceduralSdfJobCount >
                    MaximumProceduralSdfJobsPerFrame))
            {
                // Leave the entire page at the queue head. Re-enqueuing only its
                // first job would interleave page members and split one transaction.
                break;
            }

            if (!_pending.TryDequeue(out TerrainGpuRegularMesh? mesh))
                break;

            if (mesh.IsReleased)
            {
                TryFinalizePageAfterDiscard(commandBuffer, slot, outputPage);
                continue;
            }
            if (mesh.IsRetired)
            {
                mesh.ReleaseAll();
                TryFinalizePageAfterDiscard(commandBuffer, slot, outputPage);
                continue;
            }

            outputPage = mesh.OutputPage;
            if (!outputPage.IsSealed)
            {
                outputPage.Seal();
                if (ReferenceEquals(_enqueuePage, outputPage))
                    _enqueuePage = null;
                outputPage.ReadbackIndex = slot.OutputPages.Count;
                slot.OutputPages.Add(outputPage);
            }
            VkDescriptorSet descriptorSet = AllocateDescriptorSet(slot);
            UpdateDescriptorSet(descriptorSet, mesh);
            outputPage.LastDescriptorSet = descriptorSet;

            Span<VkDescriptorSet> sets = stackalloc VkDescriptorSet[1] { descriptorSet };

            if (!initializedStatusBuffer && slot.OutputPages.Count == 1)
            {
                Span<uint> statusWords = new(
                    (void*)slot.CountInfo.PMappedData,
                    MaximumJobsPerFrame * _countStrideWords);
                statusWords.Clear();
                VkResult flush = _allocator.FlushAllocation(
                    slot.CountAllocation,
                    ByteSize.Zero,
                    ByteSize.Of<uint>(statusWords.Length));
                if (flush != VkResult.Success)
                    throw new InvalidOperationException(
                        $"GPU terrain page-status flush failed: {flush}.");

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
                    VkPipelineStageFlags.HostBit,
                    VkPipelineStageFlags.TransferBit,
                    VkDependencyFlags.None,
                    [],
                    [hostWrites],
                    []);
                initializedStatusBuffer = true;
            }

            // These are tiny per-job records. Their contents are written by the
            // compute stages; no CPU geometry capacity or triangle count is needed.
            commandBuffer.PInvoke.vkCmdFillBuffer.Invoke(
                commandBuffer.Handle,
                mesh.MetadataSlice.Buffer,
                mesh.MetadataSlice.Offset64,
                new ByteSize64((ulong)mesh.MetadataSlice.DataSize.Bytes),
                0);
            commandBuffer.PInvoke.vkCmdFillBuffer.Invoke(
                commandBuffer.Handle,
                mesh.IndirectSlice.Buffer,
                mesh.IndirectSlice.Offset64,
                new ByteSize64((ulong)mesh.IndirectSlice.DataSize.Bytes),
                0);

            if (!outputPage.AllocatorInitialized)
            {
                commandBuffer.PInvoke.vkCmdFillBuffer.Invoke(
                    commandBuffer.Handle,
                    outputPage.AllocatorSlice.Buffer,
                    outputPage.AllocatorSlice.Offset64,
                    new ByteSize64((ulong)outputPage.AllocatorSlice.DataSize.Bytes),
                    0);
                outputPage.AllocatorInitialized = true;
            }

            VkMemoryBarrier initializationReady = new()
            {
                SrcAccessMask = VkAccessFlags.TransferWriteBit,
                DstAccessMask = VkAccessFlags.ShaderReadBit | VkAccessFlags.ShaderWriteBit
            };
            commandBuffer.PipelineBarrier(
                VkPipelineStageFlags.TransferBit,
                VkPipelineStageFlags.ComputeShaderBit,
                VkDependencyFlags.None,
                [initializationReady],
                [],
                []);

            Span<uint> constants = stackalloc uint[18]
            {
                (uint)mesh.ChunkCells,
                (uint)mesh.PointsPerAxis,
                (uint)mesh.MinVoxelX,
                (uint)mesh.MinVoxelY,
                (uint)mesh.MinVoxelZ,
                (uint)mesh.LodStep,
                BitConverter.SingleToUInt32Bits(mesh.OriginMeters.X),
                BitConverter.SingleToUInt32Bits(mesh.OriginMeters.Y),
                BitConverter.SingleToUInt32Bits(mesh.OriginMeters.Z),
                BitConverter.SingleToUInt32Bits(mesh.SampleSpacingMeters),
                mesh.TransitionMask,
                mesh.HasEditOverrides ? 1u : 0u,
                BitConverter.SingleToUInt32Bits(mesh.WidthMeters),
                BitConverter.SingleToUInt32Bits(mesh.DepthMeters),
                (uint)mesh.WidthSamples,
                (uint)mesh.HeightSamples,
                (uint)mesh.DepthSamples,
                mesh.EvaluateProceduralSdfOnGpu ? 1u : 0u
            };

            if (mesh.NeedsGpuSdf)
            {
                commandBuffer.BindPipeline(
                    VkPipelineBindPoint.Compute,
                    _proceduralSdfPipeline);
                commandBuffer.BindDescriptorSets(
                    VkPipelineBindPoint.Compute,
                    _pipelineLayout,
                    0,
                    sets,
                    Span<ByteSize32>.Empty);
                // The complete per-node SDF parameters live in binding 9.
                // Push constants stay for the smaller count/allocation/emit stages.
                int sampleCount = mesh.PointsPerAxis * mesh.PointsPerAxis * mesh.PointsPerAxis;
                int facePoints = mesh.ChunkCells * 2 + 3;
                int faceInvocations = mesh.TransitionMask == 0
                    ? 0
                    : checked(BitOperations.PopCount((uint)mesh.TransitionMask) *
                        3 * facePoints * facePoints);
                int sourceInvocations = checked(sampleCount + faceInvocations);
                commandBuffer.Dispatch(
                    (sourceInvocations + WorkgroupSize - 1) / WorkgroupSize,
                    1,
                    1);
                proceduralSdfDispatched++;

                VkMemoryBarrier sourceReady = new()
                {
                    SrcAccessMask = VkAccessFlags.ShaderWriteBit,
                    DstAccessMask = VkAccessFlags.ShaderReadBit
                };
                commandBuffer.PipelineBarrier(
                    VkPipelineStageFlags.ComputeShaderBit,
                    VkPipelineStageFlags.ComputeShaderBit,
                    VkDependencyFlags.None,
                    [sourceReady],
                    [],
                    []);
            }

            commandBuffer.BindPipeline(
                VkPipelineBindPoint.Compute,
                _regularCountPipeline);
            commandBuffer.BindDescriptorSets(
                VkPipelineBindPoint.Compute,
                _pipelineLayout,
                0,
                sets,
                Span<ByteSize32>.Empty);
            Span<uint> countConstants = stackalloc uint[3]
            {
                (uint)mesh.ChunkCells,
                (uint)mesh.PointsPerAxis,
                mesh.TransitionMask
            };
            commandBuffer.PushConstants(
                _pipelineLayout,
                VkShaderStageFlags.ComputeBit,
                0,
                MemoryMarshal.AsBytes(countConstants));
            int cellCount = mesh.ChunkCells * mesh.ChunkCells * mesh.ChunkCells;
            int transitionCellCount = mesh.TransitionMask == 0
                ? 0
                : checked(BitOperations.PopCount((uint)mesh.TransitionMask) *
                    mesh.ChunkCells * mesh.ChunkCells);
            int totalCellCount = checked(cellCount + transitionCellCount);
            commandBuffer.Dispatch(
                (totalCellCount + WorkgroupSize - 1) / WorkgroupSize,
                1,
                1);

            VkMemoryBarrier countReady = new()
            {
                SrcAccessMask = VkAccessFlags.ShaderWriteBit,
                DstAccessMask = VkAccessFlags.ShaderReadBit | VkAccessFlags.ShaderWriteBit
            };
            commandBuffer.PipelineBarrier(
                VkPipelineStageFlags.ComputeShaderBit,
                VkPipelineStageFlags.ComputeShaderBit,
                VkDependencyFlags.None,
                [countReady],
                [],
                []);

            commandBuffer.BindPipeline(
                VkPipelineBindPoint.Compute,
                _regularAllocationPipeline);
            commandBuffer.BindDescriptorSets(
                VkPipelineBindPoint.Compute,
                _pipelineLayout,
                0,
                sets,
                Span<ByteSize32>.Empty);
            Span<uint> allocationConstants = stackalloc uint[1]
            {
                outputPage.CapacityVertices
            };
            commandBuffer.PushConstants(
                _pipelineLayout,
                VkShaderStageFlags.ComputeBit,
                0,
                MemoryMarshal.AsBytes(allocationConstants));
            commandBuffer.Dispatch(1, 1, 1);

            VkMemoryBarrier allocationReady = new()
            {
                SrcAccessMask = VkAccessFlags.ShaderWriteBit,
                DstAccessMask = VkAccessFlags.ShaderReadBit | VkAccessFlags.ShaderWriteBit
            };
            commandBuffer.PipelineBarrier(
                VkPipelineStageFlags.ComputeShaderBit,
                VkPipelineStageFlags.ComputeShaderBit,
                VkDependencyFlags.None,
                [allocationReady],
                [],
                []);

            constants[11] = outputPage.CapacityVertices;
            constants[14] = checked((uint)mesh.PageMeshIndex);
            commandBuffer.BindPipeline(VkPipelineBindPoint.Compute, _pipeline);
            commandBuffer.BindDescriptorSets(
                VkPipelineBindPoint.Compute,
                _pipelineLayout,
                0,
                sets,
                Span<ByteSize32>.Empty);
            commandBuffer.PushConstants(
                _pipelineLayout,
                VkShaderStageFlags.ComputeBit,
                0,
                MemoryMarshal.AsBytes(constants));
            commandBuffer.Dispatch(
                (totalCellCount + WorkgroupSize - 1) / WorkgroupSize,
                1,
                1);

            mesh.MarkComputeUsed(frameIndex, frameSerial);
            slot.Jobs.Add(mesh);
            dispatched++;
            outputPage.RecordedJobs++;
            if (outputPage.RecordedJobs == outputPage.MeshCount)
                RecordPageStatusReadback(commandBuffer, slot, outputPage, descriptorSet);
        }

        if (dispatched > 0)
        {
            VkMemoryBarrier geometryReady = new()
            {
                SrcAccessMask = VkAccessFlags.ShaderWriteBit,
                DstAccessMask =
                    VkAccessFlags.VertexAttributeReadBit |
                    VkAccessFlags.IndirectCommandReadBit
            };
            commandBuffer.PipelineBarrier(
                VkPipelineStageFlags.ComputeShaderBit,
                VkPipelineStageFlags.VertexInputBit |
                    VkPipelineStageFlags.DrawIndirectBit,
                VkDependencyFlags.None,
                [geometryReady],
                [],
                []);

            TerrainDiagnostics.Gpu(
                $"GPU_REGULAR_MESH_DISPATCH jobs={dispatched} " +
                $"pages={slot.OutputPages.Count} " +
                $"proceduralSdf={proceduralSdfDispatched} " +
                "count=GPU allocation=GPU emission=GPU");
        }

        return dispatched;
    }

    private void TryFinalizePageAfterDiscard(
        CommandBuffer commandBuffer,
        FrameSlot slot,
        TerrainGpuOutputPage outputPage)
    {
        if (outputPage.IsReleased ||
            outputPage.ReadbackRecorded ||
            !outputPage.IsSealed ||
            outputPage.MeshCount == 0 ||
            outputPage.RecordedJobs != outputPage.MeshCount ||
            outputPage.LastDescriptorSet.IsNull())
            return;

        RecordPageStatusReadback(
            commandBuffer,
            slot,
            outputPage,
            outputPage.LastDescriptorSet);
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
            TerrainGpuOutputPage replacement = new(_arena, nextCapacity);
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
        if (!_regularAllocationPipeline.IsNull())
            _device.DestroyPipeline(_regularAllocationPipeline, null);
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
            ComputeShader,
            ShaderKind.ComputeShader,
            "terrain-transvoxel-regular"u8,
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
        CreateRegularAllocationPipeline();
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
        ByteSize size = ByteSize.Of<uint>(MaximumJobsPerFrame * _countStrideWords);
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

    private void CreateRegularAllocationPipeline()
    {
        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();
        using var spirv = compiler.Compile(
            AllocationShader,
            ShaderKind.ComputeShader,
            "terrain-regular-output-allocation"u8,
            "main"u8,
            options);

        VkShaderModule shaderModule = ShaderModuleExtensions.FromSpirv(
            _device,
            new ReadOnlySpan<byte>(spirv.GetBytes(), (int)spirv.GetLength()),
            null);
        try
        {
            _regularAllocationPipeline = _device.CreateComputePipeline(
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

    private void UpdateDescriptorSet(
        VkDescriptorSet descriptorSet,
        TerrainGpuRegularMesh mesh)
    {
        Span<VkDescriptorBufferInfo> buffers =
            stackalloc VkDescriptorBufferInfo[BindingCount]
            {
                ToDescriptor(mesh.SamplesSlice),
                ToDescriptor(_regularLookupTable),
                ToDescriptor(mesh.VertexSlice),
                ToDescriptor(mesh.IndirectSlice),
                ToDescriptor(mesh.MetadataSlice),
                ToDescriptor(
                    mesh.SourceTable is not null &&
                    mesh.SourceTable.PageTableSlice.Segment is not null
                        ? mesh.SourceTable.PageTableSlice
                        : _dummyEditOverridesSlice),
                ToDescriptor(mesh.OutputPage.AllocatorSlice),
                ToDescriptor(_transitionLookupTable),
                ToDescriptor(
                    _sourcePageCache is not null &&
                    _sourcePageCache.PageStorage.Segment is not null
                        ? _sourcePageCache.PageStorage
                        : _dummyEditOverridesSlice),
                ToDescriptor(mesh.NodeSlice.Segment is not null
                    ? mesh.NodeSlice
                    : _dummyEditOverridesSlice)
            };

        Span<VkWriteDescriptorSet> writes =
            stackalloc VkWriteDescriptorSet[BindingCount];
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

        layout(set = 0, binding = 6, std430) buffer OutputAllocator
        {
            uint nextVertex;
            uint overflow;
            uint drawVertexCount0;
            uint drawInstanceCount0;
            uint drawFirstVertex0;
            uint drawFirstInstance0;
            uint drawVertexCount1;
            uint drawInstanceCount1;
            uint drawFirstVertex1;
            uint drawFirstInstance1;
        } allocator;

        void main()
        {
            uint vertexCount = allocator.overflow == 0u
                ? allocator.nextVertex
                : 0u;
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

    private static ReadOnlySpan<byte> AllocationShader =>
        """
        #version 450

        layout(local_size_x = 1, local_size_y = 1, local_size_z = 1) in;

        layout(set = 0, binding = 3, std430) writeonly buffer DrawArguments
        {
            uint vertexCount;
            uint instanceCount;
            uint firstVertex;
            uint firstInstance;
            uint vertexCapacity;
            uint overflow;
        } drawArgs;

        layout(set = 0, binding = 4, std430) buffer JobMetadata
        {
            uint activeCellCount;
            uint triangleCount;
            uint outputVertexOffset;
            uint status;
        } job;

        layout(set = 0, binding = 6, std430) buffer OutputAllocator
        {
            uint nextVertex;
            uint overflow;
            uint drawVertexCount;
            uint drawInstanceCount;
            uint drawFirstVertex;
            uint drawFirstInstance;
        } allocator;

        layout(push_constant) uniform AllocationPush
        {
            uint outputCapacity;
        } params;

        void main()
        {
            uint requiredVertices = job.triangleCount * 3u;
            drawArgs.vertexCount = 0u;
            drawArgs.instanceCount = 1u;
            drawArgs.firstVertex = 0u;
            drawArgs.firstInstance = 0u;
            drawArgs.vertexCapacity = 0u;
            drawArgs.overflow = 0u;
            job.outputVertexOffset = 0u;
            job.status = 0u;

            if (requiredVertices == 0u)
                return;

            uint outputOffset = atomicAdd(allocator.nextVertex, requiredVertices);
            if (outputOffset > params.outputCapacity)
            {
                atomicOr(allocator.overflow, 1u);
                job.status = 1u;
                drawArgs.overflow = 1u;
                return;
            }

            if (requiredVertices > params.outputCapacity - outputOffset)
            {
                atomicOr(allocator.overflow, 1u);
                job.status = 1u;
                drawArgs.overflow = 1u;
                return;
            }

            job.outputVertexOffset = outputOffset;
            drawArgs.firstVertex = outputOffset;
            drawArgs.vertexCapacity = requiredVertices;
        }
        """u8;

    private static ReadOnlySpan<byte> ComputeShader =>
        """
        #version 450

        layout(local_size_x = 64, local_size_y = 1, local_size_z = 1) in;

        layout(set = 0, binding = 0, std430) readonly buffer SourceSamples
        {
            uint sourceWords[];
        };

        layout(set = 0, binding = 1, std430) readonly buffer RegularLookup
        {
            uint lookupWords[];
        };

        layout(set = 0, binding = 2, std430) writeonly buffer OutputVertices
        {
            uint outputWords[];
        };

        layout(set = 0, binding = 3, std430) buffer DrawArguments
        {
            uint vertexCount;
            uint instanceCount;
            uint firstVertex;
            uint firstInstance;
            uint vertexCapacity;
            uint overflow;
        } drawArgs;

        layout(set = 0, binding = 4, std430) readonly buffer JobMetadata
        {
            uint activeCellCount;
            uint triangleCount;
            uint outputVertexOffset;
            uint status;
        } job;

        layout(set = 0, binding = 6, std430) buffer OutputAllocator
        {
            uint nextVertex;
            uint overflow;
            uint drawVertexCount;
            uint drawInstanceCount;
            uint drawFirstVertex;
            uint drawFirstInstance;
        } allocator;

        layout(set = 0, binding = 7, std430) readonly buffer TransitionLookup
        {
            uint transitionWords[];
        };

        layout(push_constant) uniform MeshPush
        {
            uint cells;
            uint points;
            uint minX;
            uint minY;
            uint minZ;
            uint step;
            uint originXBits;
            uint originYBits;
            uint originZBits;
            uint spacingBits;
            uint transitionMask;
            uint outputCapacity;
            uint widthMetersBits;
            uint depthMetersBits;
            uint pageMeshIndex;
        } params;

        const uint TRANSITION_LOC_U[13] = uint[13](
            0u, 1u, 2u, 0u, 1u, 2u, 0u, 1u, 2u, 0u, 2u, 0u, 2u);
        const uint TRANSITION_LOC_V[13] = uint[13](
            0u, 0u, 0u, 1u, 1u, 1u, 2u, 2u, 2u, 0u, 0u, 2u, 2u);
        const uint TRANSITION_LOC_SOURCE[13] = uint[13](
            0u, 1u, 2u, 3u, 4u, 5u, 6u, 7u, 8u, 0u, 2u, 6u, 8u);

        uint sampleIndex(uint x, uint y, uint z)
        {
            return x + params.points * (y + params.points * z);
        }

        float sampleAt(uint x, uint y, uint z)
        {
            return uintBitsToFloat(sourceWords[sampleIndex(x, y, z) * 2u]);
        }

        uint resolveMaterialFlags(uint packed, int voxelX, int voxelY, int voxelZ)
        {
            uint material = packed & 65535u;
            uint flags = packed & 0xffff0000u;
            if (material != 0u)
                return packed;

            float spacing = uintBitsToFloat(params.spacingBits);
            float localX = float(voxelX) * spacing;
            float localY = float(voxelY) * spacing;
            float localZ = float(voxelZ) * spacing;
            float centerX = uintBitsToFloat(params.widthMetersBits) * 0.5;
            float centerZ = uintBitsToFloat(params.depthMetersBits) * 0.5;
            bool insideMassif =
                abs(localX - centerX) <= 175.0 &&
                abs(localZ - centerZ) <= 60.0;
            if (insideMassif && localY >= 29.0 && localY < 48.0)
                return 2u | flags;
            if (insideMassif && localY >= 54.0 && localY < 92.0)
                return 3u | flags;
            return 1u | flags;
        }

        uint materialAt(uint x, uint y, uint z)
        {
            uint packed = sourceWords[sampleIndex(x, y, z) * 2u + 1u];
            int voxelX = int(params.minX) + (int(x) - 1) * int(params.step);
            int voxelY = int(params.minY) + (int(y) - 1) * int(params.step);
            int voxelZ = int(params.minZ) + (int(z) - 1) * int(params.step);
            return resolveMaterialFlags(packed, voxelX, voxelY, voxelZ);
        }

        vec3 gradientAt(uint x, uint y, uint z)
        {
            return vec3(
                sampleAt(x + 1u, y, z) - sampleAt(x - 1u, y, z),
                sampleAt(x, y + 1u, z) - sampleAt(x, y - 1u, z),
                sampleAt(x, y, z + 1u) - sampleAt(x, y, z - 1u));
        }

        vec3 applySecondaryShift(vec3 position, vec3 normal)
        {
            if (params.transitionMask == 0u)
                return position;

            float cell = float(params.step);
            float maximum = float(params.cells) * cell;
            vec3 delta = vec3(0.0);
            bool anyNear = false;

            for (int axis = 0; axis < 3; axis++)
            {
                float component = position[axis];
                if (component < cell)
                {
                    anyNear = true;
                    if ((params.transitionMask & (1u << uint(axis * 2))) == 0u)
                        return position;
                    delta[axis] = 0.25 * (cell - component);
                }
                else if (component > maximum - cell)
                {
                    anyNear = true;
                    if ((params.transitionMask & (1u << uint(axis * 2 + 1))) == 0u)
                        return position;
                    delta[axis] = 0.25 * (maximum - cell - component);
                }
            }

            if (!anyNear)
                return position;
            return position + (delta - normal * dot(normal, delta));
        }

        void createRegularVertex(
            uint cellX,
            uint cellY,
            uint cellZ,
            uint edgeCode,
            float cornerDensity[8],
            out vec3 worldPosition,
            out vec3 normal)
        {
            uint v0 = (edgeCode >> 4u) & 15u;
            uint v1 = edgeCode & 15u;

            uint sample0 = sampleIndex(
                cellX + 1u + (v0 & 1u),
                cellY + 1u + ((v0 >> 1u) & 1u),
                cellZ + 1u + ((v0 >> 2u) & 1u));
            uint sample1 = sampleIndex(
                cellX + 1u + (v1 & 1u),
                cellY + 1u + ((v1 >> 1u) & 1u),
                cellZ + 1u + ((v1 >> 2u) & 1u));
            if (sample0 > sample1)
            {
                uint swap = v0;
                v0 = v1;
                v1 = swap;
            }

            float d0 = cornerDensity[v0];
            float d1 = cornerDensity[v1];
            float t = d1 == 0.0 ? 1.0 : (d0 == 0.0 ? 0.0 : d0 / (d0 - d1));

            vec3 p0 = vec3(
                float(cellX + (v0 & 1u)),
                float(cellY + ((v0 >> 1u) & 1u)),
                float(cellZ + ((v0 >> 2u) & 1u))) * float(params.step);
            vec3 p1 = vec3(
                float(cellX + (v1 & 1u)),
                float(cellY + ((v1 >> 1u) & 1u)),
                float(cellZ + ((v1 >> 2u) & 1u))) * float(params.step);

            uint x0 = cellX + 1u + (v0 & 1u);
            uint y0 = cellY + 1u + ((v0 >> 1u) & 1u);
            uint z0 = cellZ + 1u + ((v0 >> 2u) & 1u);
            uint x1 = cellX + 1u + (v1 & 1u);
            uint y1 = cellY + 1u + ((v1 >> 1u) & 1u);
            uint z1 = cellZ + 1u + ((v1 >> 2u) & 1u);

            vec3 g0 = gradientAt(x0, y0, z0);
            vec3 g1 = gradientAt(x1, y1, z1);
            vec3 gradient = g0 + t * (g1 - g0);
            float gradientLengthSquared = dot(gradient, gradient);
            normal = gradientLengthSquared > 1e-12
                ? gradient * inversesqrt(gradientLengthSquared)
                : vec3(0.0, 1.0, 0.0);

            vec3 localPosition = p0 + t * (p1 - p0);
            localPosition = applySecondaryShift(localPosition, normal);
            vec3 origin = vec3(
                uintBitsToFloat(params.originXBits),
                uintBitsToFloat(params.originYBits),
                uintBitsToFloat(params.originZBits));
            float spacing = uintBitsToFloat(params.spacingBits);
            worldPosition = origin +
                (vec3(
                    float(int(params.minX)),
                    float(int(params.minY)),
                    float(int(params.minZ))) + localPosition) * spacing;
        }

        uint facePoints()
        {
            return params.cells * 2u + 3u;
        }

        uint faceSampleIndex(uint face, uint layer, int u, int v)
        {
            uint points = facePoints();
            uint mainSampleCount = params.points * params.points * params.points;
            int maximum = int(points) - 1;
            uint cu = uint(clamp(u + 1, 0, maximum));
            uint cv = uint(clamp(v + 1, 0, maximum));
            uint faceSlot = uint(bitCount(
                params.transitionMask & ((1u << face) - 1u)));
            return mainSampleCount +
                (faceSlot * 3u + layer) * points * points + cu + cv * points;
        }

        float faceSampleAtLayer(uint face, uint layer, int u, int v)
        {
            return uintBitsToFloat(
                sourceWords[faceSampleIndex(face, layer, u, v) * 2u]);
        }

        float faceSampleAt(uint face, int u, int v)
        {
            return faceSampleAtLayer(face, 0u, u, v);
        }

        uint faceMaterialAt(uint face, int u, int v, int voxelX, int voxelY, int voxelZ)
        {
            uint sample = faceSampleIndex(face, 0u, u, v);
            uint packed = sourceWords[sample * 2u + 1u];
            return resolveMaterialFlags(packed, voxelX, voxelY, voxelZ);
        }

        vec3 transitionLocationPosition(uint face, uint cx, uint cy, uint location)
        {
            uint axisN = face >> 1u;
            uint axisU = axisN == 0u ? 1u : 0u;
            uint axisV = axisN == 2u ? 1u : 2u;
            uint fineStep = max(params.step >> 1u, 1u);
            uint u = (2u * cx + TRANSITION_LOC_U[location]) * fineStep;
            uint v = (2u * cy + TRANSITION_LOC_V[location]) * fineStep;
            uint plane = (face & 1u) != 0u ? params.cells * params.step : 0u;

            vec3 position = vec3(0.0);
            position[axisN] = float(plane);
            position[axisU] = float(u);
            position[axisV] = float(v);
            return position;
        }

        float transitionLocationDensity(
            uint face,
            uint cx,
            uint cy,
            uint location)
        {
            uint sourceLocation = TRANSITION_LOC_SOURCE[location];
            uint u = 2u * cx + TRANSITION_LOC_U[sourceLocation];
            uint v = 2u * cy + TRANSITION_LOC_V[sourceLocation];
            return faceSampleAt(face, int(u), int(v));
        }

        vec3 transitionLocationGradient(
            uint face,
            uint cx,
            uint cy,
            uint location)
        {
            uint axisN = face >> 1u;
            uint axisU = axisN == 0u ? 1u : 0u;
            uint axisV = axisN == 2u ? 1u : 2u;
            uint fu = 2u * cx + TRANSITION_LOC_U[location];
            uint fv = 2u * cy + TRANSITION_LOC_V[location];

            uint coarseX = 1u;
            uint coarseY = 1u;
            uint coarseZ = 1u;
            uint coarseU = 1u + fu / 2u;
            uint coarseV = 1u + fv / 2u;
            uint coarseN = 1u + (((face & 1u) != 0u) ? params.cells : 0u);
            if (axisU == 0u) coarseX = coarseU;
            else if (axisU == 1u) coarseY = coarseU;
            else coarseZ = coarseU;
            if (axisV == 0u) coarseX = coarseV;
            else if (axisV == 1u) coarseY = coarseV;
            else coarseZ = coarseV;
            if (axisN == 0u) coarseX = coarseN;
            else if (axisN == 1u) coarseY = coarseN;
            else coarseZ = coarseN;

            vec3 gradient = gradientAt(coarseX, coarseY, coarseZ);
            if (location >= 9u)
                return gradient;

            int u = int(fu);
            int v = int(fv);
            float uGradient =
                faceSampleAt(face, u + 1, v) -
                faceSampleAt(face, u - 1, v);
            float vGradient =
                faceSampleAt(face, u, v + 1) -
                faceSampleAt(face, u, v - 1);
            float normalGradient =
                faceSampleAtLayer(face, 2u, u, v) -
                faceSampleAtLayer(face, 1u, u, v);
            gradient[axisU] = uGradient;
            gradient[axisV] = vGradient;
            gradient[axisN] = normalGradient;
            return gradient;
        }

        void createTransitionVertex(
            uint face,
            uint cx,
            uint cy,
            uint edgeCode,
            float locationDensity[13],
            out vec3 worldPosition,
            out vec3 normal)
        {
            uint l0 = (edgeCode >> 4u) & 15u;
            uint l1 = edgeCode & 15u;
            float d0 = locationDensity[l0];
            float d1 = locationDensity[l1];
            float t = d1 == 0.0 ? 1.0 : (d0 == 0.0 ? 0.0 : d0 / (d0 - d1));
            vec3 p0 = transitionLocationPosition(face, cx, cy, l0);
            vec3 p1 = transitionLocationPosition(face, cx, cy, l1);
            vec3 g0 = transitionLocationGradient(face, cx, cy, l0);
            vec3 g1 = transitionLocationGradient(face, cx, cy, l1);
            vec3 gradient = g0 + t * (g1 - g0);
            float gradientLengthSquared = dot(gradient, gradient);
            normal = gradientLengthSquared > 1e-12
                ? gradient * inversesqrt(gradientLengthSquared)
                : vec3(0.0, 1.0, 0.0);

            vec3 localPosition = p0 + t * (p1 - p0);
            if (l0 >= 9u)
                localPosition = applySecondaryShift(localPosition, normal);

            vec3 origin = vec3(
                uintBitsToFloat(params.originXBits),
                uintBitsToFloat(params.originYBits),
                uintBitsToFloat(params.originZBits));
            float spacing = uintBitsToFloat(params.spacingBits);
            worldPosition = origin +
                (vec3(
                    float(int(params.minX)),
                    float(int(params.minY)),
                    float(int(params.minZ))) + localPosition) * spacing;
        }

        void writeVertex(uint vertex, vec3 position, vec3 normal, uint material)
        {
            uint dst = vertex * 8u;
            outputWords[dst + 0u] = floatBitsToUint(position.x);
            outputWords[dst + 1u] = floatBitsToUint(position.y);
            outputWords[dst + 2u] = floatBitsToUint(position.z);
            outputWords[dst + 3u] = floatBitsToUint(normal.x);
            outputWords[dst + 4u] = floatBitsToUint(normal.y);
            outputWords[dst + 5u] = floatBitsToUint(normal.z);
            outputWords[dst + 6u] = material;
            outputWords[dst + 7u] = params.pageMeshIndex;
        }

        void emitTransitionCell(uint face, uint cx, uint cy)
        {
            uint classOffset = transitionWords[3];
            uint faceCaseCount = transitionWords[0];
            uint cellDataOffset = classOffset + faceCaseCount;
            uint vertexStride = transitionWords[2];
            uint facePointsValue = facePoints();

            uint caseCode = 0u;
            float locationDensity[13];
            for (uint location = 0u; location < 13u; location++)
                locationDensity[location] = 0.0;

            for (uint location = 0u; location < 9u; location++)
            {
                uint u = 2u * cx + TRANSITION_LOC_U[location];
                uint v = 2u * cy + TRANSITION_LOC_V[location];
                float density = faceSampleAt(face, int(u), int(v));
                locationDensity[location] = density;
                const uint caseWeights[9] = uint[9](
                    0x01u, 0x02u, 0x04u,
                    0x80u, 0x100u, 0x08u,
                    0x40u, 0x20u, 0x10u);
                if (density < 0.0)
                    caseCode |= caseWeights[location];
            }
            locationDensity[9] = locationDensity[0];
            locationDensity[10] = locationDensity[2];
            locationDensity[11] = locationDensity[6];
            locationDensity[12] = locationDensity[8];

            if (caseCode == 0u || caseCode == 511u)
                return;

            uint classCode = transitionWords[classOffset + caseCode];
            uint cellClass = classCode & 0x7fu;
            bool inverted = (classCode & 0x80u) != 0u;
            uint cellOffset = cellDataOffset + cellClass * 37u;
            uint geometryCounts = transitionWords[cellOffset];
            uint vertexCountValue = geometryCounts >> 4u;
            uint triangleCountValue = geometryCounts & 15u;
            if (triangleCountValue == 0u)
                return;

            uint firstSolid = 0u;
            bool hasMaterial = false;
            int axisN = int(face >> 1u);
            int axisU = axisN == 0 ? 1 : 0;
            int axisV = axisN == 2 ? 1 : 2;
            int fineStep = int(max(params.step >> 1u, 1u));
            int plane = ((face & 1u) != 0u)
                ? int(params.cells * params.step)
                : 0;
            uint material = 1u;
            for (uint location = 0u; location < 9u; location++)
            {
                if (locationDensity[location] >= 0.0)
                    continue;
                uint u = 2u * cx + TRANSITION_LOC_U[location];
                uint v = 2u * cy + TRANSITION_LOC_V[location];
                int voxelX = int(params.minX);
                int voxelY = int(params.minY);
                int voxelZ = int(params.minZ);
                if (axisN == 0) voxelX += plane;
                else if (axisN == 1) voxelY += plane;
                else voxelZ += plane;
                int uOffset = int(u) * fineStep;
                int vOffset = int(v) * fineStep;
                if (axisU == 0) voxelX += uOffset;
                else if (axisU == 1) voxelY += uOffset;
                else voxelZ += uOffset;
                if (axisV == 0) voxelX += vOffset;
                else if (axisV == 1) voxelY += vOffset;
                else voxelZ += vOffset;

                uint packed = sourceWords[
                    faceSampleIndex(face, 0u, int(u), int(v)) * 2u + 1u];
                material = resolveMaterialFlags(packed, voxelX, voxelY, voxelZ);
                hasMaterial = true;
                break;
            }
            if (!hasMaterial)
                material = 1u;

            bool basisFlipsWinding =
                face == 1u || face == 2u || face == 5u;
            bool flip = inverted != basisFlipsWinding;
            uint vertexDataOffset = classOffset + faceCaseCount +
                transitionWords[1] * 37u + caseCode * vertexStride;

            for (uint triangle = 0u; triangle < triangleCountValue; triangle++)
            {
                uint a = transitionWords[cellOffset + 1u + triangle * 3u];
                uint b = transitionWords[cellOffset + 2u + triangle * 3u];
                uint c = transitionWords[cellOffset + 3u + triangle * 3u];
                uint edgeA = transitionWords[vertexDataOffset + a];
                uint edgeB = transitionWords[vertexDataOffset + b];
                uint edgeC = transitionWords[vertexDataOffset + c];

                vec3 p0, p1, p2;
                vec3 n0, n1, n2;
                createTransitionVertex(face, cx, cy, edgeA, locationDensity, p0, n0);
                createTransitionVertex(face, cx, cy, edgeB, locationDensity, p1, n1);
                createTransitionVertex(face, cx, cy, edgeC, locationDensity, p2, n2);
                if (flip)
                {
                    vec3 pSwap = p1;
                    vec3 nSwap = n1;
                    p1 = p2;
                    n1 = n2;
                    p2 = pSwap;
                    n2 = nSwap;
                }

                uint firstVertex = atomicAdd(drawArgs.vertexCount, 3u);
                if (firstVertex + 3u > drawArgs.vertexCapacity)
                {
                    atomicOr(drawArgs.overflow, 1u);
                    atomicOr(allocator.overflow, 2u);
                    atomicMin(drawArgs.vertexCount, drawArgs.vertexCapacity);
                    continue;
                }
                uint outputVertex = drawArgs.firstVertex + firstVertex;
                writeVertex(outputVertex + 0u, p0, n0, material);
                writeVertex(outputVertex + 1u, p1, n1, material);
                writeVertex(outputVertex + 2u, p2, n2, material);
            }
        }

        void main()
        {
            if (job.status != 0u)
                return;

            uint index = gl_GlobalInvocationID.x;
            uint cellCount = params.cells * params.cells * params.cells;
            if (index < cellCount)
            {
                uint x = index % params.cells;
                uint y = (index / params.cells) % params.cells;
                uint z = index / (params.cells * params.cells);

                uint baseX = x + 1u;
                uint baseY = y + 1u;
                uint baseZ = z + 1u;
                float cornerDensity[8];
                uint caseCode = 0u;

                for (uint corner = 0u; corner < 8u; corner++)
                {
                    uint sx = baseX + (corner & 1u);
                    uint sy = baseY + ((corner >> 1u) & 1u);
                    uint sz = baseZ + ((corner >> 2u) & 1u);
                    float d = sampleAt(sx, sy, sz);
                    cornerDensity[corner] = d;
                    if (d < 0.0)
                        caseCode |= 1u << corner;
                }

                if (caseCode == 0u || caseCode == 255u)
                    return;

                uint classIndex = lookupWords[caseCode];
                uint cellOffset = 256u + classIndex * 16u;
                uint geometryCounts = lookupWords[cellOffset];
                uint triangleCountValue = geometryCounts & 15u;
                if (triangleCountValue == 0u)
                    return;

                uint material = 1u;
                for (uint corner = 0u; corner < 8u; corner++)
                {
                    if (cornerDensity[corner] >= 0.0)
                        continue;
                    uint sx = baseX + (corner & 1u);
                    uint sy = baseY + ((corner >> 1u) & 1u);
                    uint sz = baseZ + ((corner >> 2u) & 1u);
                    material = materialAt(sx, sy, sz);
                    break;
                }

                for (uint triangle = 0u; triangle < triangleCountValue; triangle++)
                {
                    uint vIndex0 = lookupWords[cellOffset + 1u + triangle * 3u];
                    uint vIndex1 = lookupWords[cellOffset + 2u + triangle * 3u];
                    uint vIndex2 = lookupWords[cellOffset + 3u + triangle * 3u];

                    vec3 p0, p1, p2;
                    vec3 n0, n1, n2;
                    uint vertexOffset = 512u + caseCode * 12u;
                    createRegularVertex(x, y, z, lookupWords[vertexOffset + vIndex0], cornerDensity, p0, n0);
                    createRegularVertex(x, y, z, lookupWords[vertexOffset + vIndex1], cornerDensity, p1, n1);
                    createRegularVertex(x, y, z, lookupWords[vertexOffset + vIndex2], cornerDensity, p2, n2);

                    uint firstVertex = atomicAdd(drawArgs.vertexCount, 3u);
                    if (firstVertex + 3u > drawArgs.vertexCapacity)
                    {
                        atomicOr(drawArgs.overflow, 1u);
                        atomicOr(allocator.overflow, 2u);
                        atomicMin(drawArgs.vertexCount, drawArgs.vertexCapacity);
                        continue;
                    }

                    uint outputVertex = drawArgs.firstVertex + firstVertex;
                    writeVertex(outputVertex + 0u, p0, n0, material);
                    writeVertex(outputVertex + 1u, p1, n1, material);
                    writeVertex(outputVertex + 2u, p2, n2, material);
                }
                return;
            }

            uint transitionCellCount =
                uint(bitCount(params.transitionMask)) *
                params.cells * params.cells;
            uint transitionIndex = index - cellCount;
            if (transitionIndex >= transitionCellCount)
                return;
            uint cellsPerFace = params.cells * params.cells;
            uint faceSlot = transitionIndex / cellsPerFace;
            uint faceCell = transitionIndex - faceSlot * cellsPerFace;
            uint face = 0u;
            uint seenFaces = 0u;
            for (uint candidateFace = 0u; candidateFace < 6u; candidateFace++)
            {
                if ((params.transitionMask & (1u << candidateFace)) == 0u)
                    continue;
                if (seenFaces == faceSlot)
                {
                    face = candidateFace;
                    break;
                }
                seenFaces++;
            }
            uint cx = faceCell % params.cells;
            uint cy = faceCell / params.cells;
            emitTransitionCell(face, cx, cy);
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
    private readonly List<TerrainGpuRegularMesh> _meshes = new(TerrainGpuRegularMesher.MaximumMeshesPerOutputPage);
    private int _nextMeshIndex;
    private int _liveMeshCount;
    private int _proceduralSdfJobCount;
    private bool _allMeshesHaveCpuReference = true;
    private long _expectedVertexCount;
    private int _released;

    public TerrainGpuBufferArena.BufferSlice VertexSlice { get; }
    public TerrainGpuBufferArena.BufferSlice AllocatorSlice { get; }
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
        (uint)(CapacityBytes / (ulong)TerrainGpuRegularMesher.VertexStrideBytes));
    public int MeshCount => _meshes.Count;
    public bool IsFull => _nextMeshIndex >= TerrainGpuRegularMesher.MaximumMeshesPerOutputPage;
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
        (long)UsedVertices * TerrainGpuRegularMesher.VertexStrideBytes);
    public bool IsReleased => Volatile.Read(ref _released) != 0;

    public TerrainGpuOutputPage(TerrainGpuBufferArena arena, ulong capacityBytes)
    {
        _arena = arena;
        CapacityBytes = capacityBytes;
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
        Vector3 boundsMax)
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
        if ((uint)index >= 8u)
            throw new ArgumentOutOfRangeException(nameof(index));
        PageMeshIndex = index;
    }

    public void Rehome(TerrainGpuOutputPage newOutputPage)
    {
        ObjectDisposedException.ThrowIf(IsReleased, this);
        ArgumentNullException.ThrowIfNull(newOutputPage);

        TerrainGpuOutputPage oldPage = _outputPage;
        TerrainGpuBufferArena.BufferSlice oldMetadata = MetadataSlice;
        TerrainGpuBufferArena.BufferSlice oldIndirect = IndirectSlice;
        MetadataSlice = _arena.AllocateStorage(ByteSize.Of<uint>(4));
        try
        {
            IndirectSlice = _arena.AllocateStorage(ByteSize.Of<uint>(6));
        }
        catch
        {
            _arena.Free(MetadataSlice);
            MetadataSlice = oldMetadata;
            throw;
        }

        _outputPage = newOutputPage;
        newOutputPage.Add(this);
        _arena.Free(oldMetadata);
        _arena.Free(oldIndirect);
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

        _arena.FreeAfterUploads(SamplesSlice);
        if (_ownsNodeSlice)
            _arena.FreeAfterUploads(NodeSlice);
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
