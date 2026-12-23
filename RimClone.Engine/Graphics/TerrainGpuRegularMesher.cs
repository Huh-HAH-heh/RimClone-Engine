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
/// GPU regular-cell Transvoxel extraction. Eligible nodes evaluate procedural SDF
/// on the GPU and apply sparse immutable edit-page overrides uploaded by the CPU.
/// Bounded output is reserved before dispatch; no triangle-count readback or CPU
/// allocation round-trip is required. Transition faces remain CPU-side until Commit 2.
/// </summary>
internal sealed unsafe class TerrainGpuRegularMesher : IDisposable
{
    private const int BindingCount = 7;
    private const int WorkgroupSize = 64;
    private const int MaximumJobsPerFrame = 256;
    private const int MaximumProceduralSdfJobsPerFrame = 8;
    private const int DescriptorPageSets = 256;
    private const int MaxRegularTrianglesPerCell = 5;
    private const int OutputVerticesPerFaceCell = 64;
    private const int VertexStrideBytes = 28;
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
        public VkBuffer StatusBuffer;
        public VmaAllocation StatusAllocation;
        public VmaAllocationInfo StatusInfo;
    }

    private readonly DeviceEx _device;
    private readonly VmaAllocator _allocator;
    private readonly TerrainGpuBufferArena _arena;
    private readonly ulong _statusStrideBytes;
    private readonly int _statusStrideWords;
    private readonly ConcurrentQueue<TerrainGpuRegularMesh> _pending = new();
    private readonly ConcurrentQueue<(TerrainLodNodeKey Node, byte TransitionMask)> _failedNodes = new();
    private readonly FrameSlot[] _frameSlots = [new(), new()];

    private DescriptorSetLayoutEx? _descriptorSetLayout;
    private VkPipelineLayout _pipelineLayout;
    private VkPipeline _pipeline;
    private VkPipeline _proceduralSdfPipeline;
    private VkPipeline _finalizePipeline;
    private TerrainGpuBufferArena.BufferSlice _regularLookupTable;
    private TerrainGpuBufferArena.BufferSlice _dummyCountSlice;
    private TerrainGpuBufferArena.BufferSlice _dummyEditOverridesSlice;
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
        _statusStrideBytes = checked(
            ((sizeof(uint) + alignmentBytes - 1UL) / alignmentBytes) * alignmentBytes);
        _statusStrideWords = checked((int)(_statusStrideBytes / sizeof(uint)));

        if (System.Runtime.CompilerServices.Unsafe.SizeOf<TerrainGpuVertex>() != VertexStrideBytes)
            throw new InvalidOperationException(
                $"GPU terrain vertex stride mismatch. Shader writes {VertexStrideBytes} bytes, " +
                $"but TerrainGpuVertex occupies {System.Runtime.CompilerServices.Unsafe.SizeOf<TerrainGpuVertex>()} bytes.");

        try
        {
            CreateDescriptorLayout();
            CreatePipelineLayout();
            CreatePipeline();
            CreateFinalizePipeline();
            CreateStatusSupport();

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
            _dummyCountSlice = _arena.UploadStorage<uint>([0u, 0u]);
            _dummyEditOverridesSlice = _arena.UploadStorage<uint>([0u, 0u, 0u]);

            if (TerrainGpuSourceSampleBlock.ProceduralSdfRequested)
                CreateProceduralSdfSupport();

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
        TerrainGpuBufferArena.BufferSlice vertexSlice = default;
        TerrainGpuBufferArena.BufferSlice indirectSlice = default;
        TerrainGpuBufferArena.BufferSlice editOverridesSlice = _dummyEditOverridesSlice;
        bool ownsEditOverridesSlice = false;

        try
        {
            // N=32 reserves exactly 32*32*64 = 65,536 output vertices.
            int vertexCapacity = checked(
                samples.ChunkCells * samples.ChunkCells * OutputVerticesPerFaceCell);
            int packedWordCount = checked(samples.SampleCount * 2);
            if (deferOutput)
            {
                // No CPU sample or metadata payload is needed. The SDF compute
                // dispatch writes density and material/flag words in-place.
                sampleSlice = _arena.AllocateStorage(
                    ByteSize.Of<uint>(packedWordCount));

                ReadOnlySpan<uint> editOverrides = samples.EditOverrides;
                if (!editOverrides.IsEmpty)
                {
                    editOverridesSlice = _arena.UploadStorage<uint>(editOverrides);
                    ownsEditOverridesSlice = true;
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

                    sampleSlice = _arena.UploadStorage<uint>(
                        packedSource.AsSpan(0, packedWordCount));
                }
                finally
                {
                    ArrayPool<uint>.Shared.Return(packedSource, clearArray: false);
                }
            }

            ByteSize vertexBytes = ByteSize.Of(
                (nuint)checked(vertexCapacity * VertexStrideBytes));
            vertexSlice = _arena.AllocateStorage(vertexBytes);
            Span<uint> drawCommand = stackalloc uint[6]
            {
                0u, 1u, 0u, 0u, checked((uint)vertexCapacity), 0u
            };
            indirectSlice = _arena.UploadStorage<uint>(drawCommand);

            var mesh = new TerrainGpuRegularMesh(
                _arena,
                sampleSlice,
                editOverridesSlice,
                ownsEditOverridesSlice,
                vertexSlice,
                indirectSlice,
                vertexCapacity,
                samples.ActiveCellCount,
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

            _pending.Enqueue(mesh);
            samples.Dispose();
            return mesh;
        }
        catch
        {
            if (ownsEditOverridesSlice && editOverridesSlice.Segment is not null)
                _arena.Free(editOverridesSlice);
            if (indirectSlice.Segment is not null)
                _arena.Free(indirectSlice);
            if (vertexSlice.Segment is not null)
                _arena.Free(vertexSlice);
            if (sampleSlice.Segment is not null)
                _arena.Free(sampleSlice);
            samples.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Records all queued regular-cell jobs into the current graphics command buffer.
    /// The transfer-to-compute barrier must already have been recorded by the caller.
    /// </summary>
    public int RecordNext(CommandBuffer commandBuffer, int frameIndex, long frameSerial)
    {
        if (_disposed || _pending.IsEmpty)
            return 0;

        FrameSlot slot = _frameSlots[frameIndex];
        int dispatched = 0;
        int proceduralSdfDispatched = 0;
        int proceduralEditedDispatched = 0;
        bool statusBufferInitialized = false;

        while (slot.Jobs.Count < MaximumJobsPerFrame &&
               _pending.TryDequeue(out TerrainGpuRegularMesh? mesh))
        {
            if (mesh.IsReleased)
                continue;
            if (mesh.IsRetired)
            {
                // A deferred second-stage mesh can be retired while it is
                // waiting in the compute queue. It has not been recorded yet,
                // so its ranges are safe to release immediately here.
                mesh.ReleaseAll();
                continue;
            }

            if (mesh.NeedsGpuSdf &&
                proceduralSdfDispatched >= MaximumProceduralSdfJobsPerFrame)
            {
                _pending.Enqueue(mesh);
                break;
            }

            int jobIndex = slot.Jobs.Count;
            if (!statusBufferInitialized)
            {
                Span<uint> statusWords = new(
                    (void*)slot.StatusInfo.PMappedData,
                    MaximumJobsPerFrame * _statusStrideWords);
                statusWords.Clear();

                ByteSize statusBytes = ByteSize.Of<uint>(statusWords.Length);
                VkResult flush = _allocator.FlushAllocation(
                    slot.StatusAllocation, ByteSize.Zero, statusBytes);
                if (flush != VkResult.Success)
                    throw new InvalidOperationException(
                        $"GPU terrain status flush failed: {flush}.");

                VkBufferMemoryBarrier hostWrites = new()
                {
                    SrcAccessMask = VkAccessFlags.HostWriteBit,
                    DstAccessMask =
                        VkAccessFlags.ShaderReadBit | VkAccessFlags.ShaderWriteBit,
                    SrcQueueFamilyIndex = -1,
                    DstQueueFamilyIndex = -1,
                    Buffer = slot.StatusBuffer,
                    Offset = ByteSize.Zero,
                    Size = statusBytes
                };
                commandBuffer.PipelineBarrier(
                    VkPipelineStageFlags.HostBit,
                    VkPipelineStageFlags.ComputeShaderBit,
                    VkDependencyFlags.None,
                    [],
                    [hostWrites],
                    []);
                statusBufferInitialized = true;
            }

            VkDescriptorSet descriptorSet = AllocateDescriptorSet(slot);
            UpdateDescriptorSet(descriptorSet, mesh, slot, jobIndex);

            Span<VkDescriptorSet> sets = stackalloc VkDescriptorSet[1]
            {
                descriptorSet
            };

            // Push slot 11 is the sparse-override presence flag for the SDF
            // pass and becomes the vertex-capacity limit for the regular mesh pass.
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
                mesh.NeedsGpuSdf
                    ? (mesh.HasEditOverrides ? 1u : 0u)
                    : (uint)mesh.VertexCapacity,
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
                    VkPipelineBindPoint.Compute, _proceduralSdfPipeline);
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

                int sampleCount = mesh.PointsPerAxis * mesh.PointsPerAxis * mesh.PointsPerAxis;
                commandBuffer.Dispatch(
                    (sampleCount + WorkgroupSize - 1) / WorkgroupSize,
                    1,
                    1);
                proceduralSdfDispatched++;
                if (mesh.HasEditOverrides)
                    proceduralEditedDispatched++;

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

            constants[11] = checked((uint)mesh.VertexCapacity);
            {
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

                int regularCellCount = mesh.ChunkCells * mesh.ChunkCells * mesh.ChunkCells;
                commandBuffer.Dispatch(
                    (regularCellCount + WorkgroupSize - 1) / WorkgroupSize,
                    1,
                    1);
            }

            // Workgroups have no global GLSL barrier. Finalize in a second tiny
            // GPU dispatch so overflow cannot be followed by a late atomicAdd.
            VkMemoryBarrier meshWrites = new()
            {
                SrcAccessMask = VkAccessFlags.ShaderWriteBit,
                DstAccessMask = VkAccessFlags.ShaderReadBit | VkAccessFlags.ShaderWriteBit
            };
            commandBuffer.PipelineBarrier(
                VkPipelineStageFlags.ComputeShaderBit,
                VkPipelineStageFlags.ComputeShaderBit,
                VkDependencyFlags.None,
                [meshWrites],
                [],
                []);
            commandBuffer.BindPipeline(
                VkPipelineBindPoint.Compute, _finalizePipeline);
            commandBuffer.BindDescriptorSets(
                VkPipelineBindPoint.Compute,
                _pipelineLayout,
                0,
                sets,
                Span<ByteSize32>.Empty);
            commandBuffer.Dispatch(1, 1, 1);

            mesh.MarkComputeUsed(frameIndex, frameSerial);
            slot.Jobs.Add(mesh);
            dispatched++;
        }

        if (dispatched > 0)
        {
            VkMemoryBarrier barrier = new()
            {
                SrcAccessMask = VkAccessFlags.ShaderWriteBit,
                DstAccessMask =
                    VkAccessFlags.VertexAttributeReadBit |
                    VkAccessFlags.IndirectCommandReadBit |
                    VkAccessFlags.HostReadBit
            };
            commandBuffer.PipelineBarrier(
                VkPipelineStageFlags.ComputeShaderBit,
                VkPipelineStageFlags.VertexInputBit |
                    VkPipelineStageFlags.DrawIndirectBit |
                    VkPipelineStageFlags.HostBit,
                VkDependencyFlags.None,
                [barrier],
                [],
                []);

            TerrainDiagnostics.Gpu(
                $"GPU_REGULAR_MESH_DISPATCH jobs={dispatched} " +
                $"proceduralSdf={proceduralSdfDispatched} " +
                $"proceduralEdited={proceduralEditedDispatched} " +
                $"outputBudget=bounded finalizer=gpu");
        }

        return dispatched;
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

    /// <summary>Call only after the matching frame fence has signalled.</summary>
    public void CompleteFrame(int frameIndex)
    {
        FrameSlot slot = _frameSlots[frameIndex];
        bool statusReadbackValid = true;
        ReadOnlySpan<uint> statusWords = ReadOnlySpan<uint>.Empty;

        if (slot.Jobs.Count > 0)
        {
            int readbackWords = checked(slot.Jobs.Count * _statusStrideWords);
            VkResult invalidate = _allocator.InvalidateAllocation(
                slot.StatusAllocation,
                ByteSize.Zero,
                ByteSize.Of<uint>(readbackWords));
            if (invalidate == VkResult.Success)
            {
                statusWords = new ReadOnlySpan<uint>(
                    (void*)slot.StatusInfo.PMappedData, readbackWords);
            }
            else
            {
                statusReadbackValid = false;
                TerrainDiagnostics.Gpu(
                    $"GPU_TERRAIN_STATUS_READBACK_ERROR frame={frameIndex} " +
                    $"jobs={slot.Jobs.Count} result={invalidate}");
            }
        }

        bool strictFailure = false;
        for (int i = 0; i < slot.Jobs.Count; i++)
        {
            TerrainGpuRegularMesh mesh = slot.Jobs[i];

            // The matching fence has signalled: these source ranges can be freed.
            mesh.ReleaseInputs();

            if (mesh.IsRetired || mesh.IsReleased)
            {
                mesh.ReleaseAll();
                continue;
            }

            bool overflow = statusReadbackValid &&
                statusWords[i * _statusStrideWords] != 0u;
            string overflowState = !statusReadbackValid
                ? "unknown"
                : overflow ? "true" : "false";

            TerrainDiagnostics.Gpu(
                $"GPU_TERRAIN_OUTPUT_STATUS node={mesh.Node} " +
                $"reservedVertices={mesh.VertexCapacity} " +
                $"overflow={overflowState} statusReadbackValid={statusReadbackValid}");

            if (overflow || !statusReadbackValid)
            {
                if (overflow)
                {
                    TerrainDiagnostics.Gpu(
                        $"GPU_TERRAIN_OUTPUT_OVERFLOW node={mesh.Node} " +
                        $"reservedVertices={mesh.VertexCapacity} overflow=true " +
                        $"vertexBytes={mesh.VertexSlice.DataSize.Bytes} " +
                        $"geometryHash={mesh.GeometryHash:X16} " +
                        $"arenaReserved={_arena.ReservedBytes} arenaFree={_arena.FreeBytes}");
                }
                else
                {
                    TerrainDiagnostics.Gpu(
                        $"GPU_TERRAIN_OUTPUT_STATUS_FAILURE node={mesh.Node} " +
                        $"reservedVertices={mesh.VertexCapacity} overflow=unknown " +
                        "statusReadbackValid=false");
                }

                mesh.ReleaseAll();
                _failedNodes.Enqueue((mesh.Node, mesh.TransitionMask));
                strictFailure = true;
                continue;
            }

            // Finalizer already ran in this command buffer. Publish only now;
            // vertex/index and indirect slices survive until old-LOD retirement.
            mesh.MarkReady();
        }

        slot.Jobs.Clear();

        foreach (DescriptorPage page in slot.Pages)
        {
            if (page.Sets.Count == 0)
                continue;

            _device.FreeDescriptorSets(page.Pool, CollectionsMarshal.AsSpan(page.Sets));
            page.Sets.Clear();
            page.Used = 0;
        }

        if (strictFailure && TerrainGpuSourceSampleBlock.StrictMeshRequested)
            throw new InvalidOperationException(
                "GPU terrain output overflow/status failure. Strict GPU mode forbids CPU fallback.");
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

            if (!slot.StatusBuffer.IsNull())
            {
                _allocator.DestroyBuffer(slot.StatusBuffer, slot.StatusAllocation);
                slot.StatusBuffer = default;
                slot.StatusAllocation = default;
                slot.StatusInfo = default;
            }
        }

        if (_regularLookupTable.Segment is not null)
            _arena.Free(_regularLookupTable);
        if (_dummyCountSlice.Segment is not null)
            _arena.Free(_dummyCountSlice);
        if (_dummyEditOverridesSlice.Segment is not null)
            _arena.Free(_dummyEditOverridesSlice);

        if (!_pipeline.IsNull())
            _device.DestroyPipeline(_pipeline, null);
        if (!_proceduralSdfPipeline.IsNull())
            _device.DestroyPipeline(_proceduralSdfPipeline, null);
        if (!_finalizePipeline.IsNull())
            _device.DestroyPipeline(_finalizePipeline, null);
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

    private void CreateFinalizePipeline()
    {
        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();
        using var spirv = compiler.Compile(
            FinalizeShader,
            ShaderKind.ComputeShader,
            "terrain-transvoxel-finalize"u8,
            "main"u8,
            options);

        VkShaderModule shaderModule = ShaderModuleExtensions.FromSpirv(
            _device,
            new ReadOnlySpan<byte>(spirv.GetBytes(), (int)spirv.GetLength()),
            null);
        try
        {
            _finalizePipeline = _device.CreateComputePipeline(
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

    private void CreateStatusSupport()
    {
        foreach (FrameSlot slot in _frameSlots)
            CreateStatusBuffer(slot);
    }

    private void CreateStatusBuffer(FrameSlot slot)
    {
        ByteSize size = ByteSize.Of<uint>(
            MaximumJobsPerFrame * _statusStrideWords);
        VkResult result = _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = size,
                Usage = VkBufferUsageFlags.StorageBufferBit
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags =
                    VmaAllocationCreateFlags.HostAccessRandomBit |
                    VmaAllocationCreateFlags.MappedBit
            },
            out slot.StatusBuffer,
            out slot.StatusAllocation,
            out slot.StatusInfo);

        if (result != VkResult.Success)
            throw new InvalidOperationException(
                $"VMA GPU terrain status buffer allocation failed: {result}.");
        if (slot.StatusInfo.PMappedData.IsNull())
        {
            _allocator.DestroyBuffer(slot.StatusBuffer, slot.StatusAllocation);
            slot.StatusBuffer = default;
            slot.StatusAllocation = default;
            slot.StatusInfo = default;
            throw new InvalidOperationException(
                "VMA returned a non-mapped GPU terrain status buffer.");
        }
    }

    private void CreateProceduralSdfSupport()
    {
        try
        {
            CreateProceduralSdfPipeline();
            _proceduralSdfAvailable = true;
            TerrainDiagnostics.Gpu(
                "GPU_PROCEDURAL_SDF_PIPELINE ready; regular GPU meshing uses bounded output");
        }
        catch (Exception exception)
        {
            if (!_proceduralSdfPipeline.IsNull())
                _device.DestroyPipeline(_proceduralSdfPipeline, null);
            _proceduralSdfPipeline = default;
            // Regular-cell extraction is independent of procedural SDF generation.
            // Uploaded CPU source samples still mesh entirely on the GPU.
            _proceduralSdfAvailable = false;
            TerrainGpuSourceSampleBlock.DisableProceduralSdf();

            TerrainDiagnostics.Gpu(
                $"GPU_PROCEDURAL_SDF_DISABLED reason=initialization-failed " +
                $"type={exception.GetType().Name} message={exception.Message}");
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
        TerrainGpuRegularMesh mesh,
        FrameSlot slot,
        int jobIndex)
    {
        VkDescriptorBufferInfo statusBufferInfo = new()
        {
            Buffer = slot.StatusBuffer,
            Offset = new ByteSize64(_statusStrideBytes * (ulong)jobIndex),
            Range = ByteSize.Of<uint>(1)
        };

        Span<VkDescriptorBufferInfo> buffers =
            stackalloc VkDescriptorBufferInfo[BindingCount]
            {
                ToDescriptor(mesh.SamplesSlice),
                ToDescriptor(_regularLookupTable),
                ToDescriptor(mesh.VertexSlice),
                ToDescriptor(mesh.IndirectSlice),
                ToDescriptor(_dummyCountSlice),
                ToDescriptor(mesh.EditOverridesSlice),
                statusBufferInfo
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

    private static ReadOnlySpan<byte> FinalizeShader =>
        """
        #version 450

        layout(local_size_x = 1, local_size_y = 1, local_size_z = 1) in;

        layout(set = 0, binding = 3, std430) buffer DrawArguments
        {
            uint vertexCount;
            uint instanceCount;
            uint firstVertex;
            uint firstInstance;
            uint vertexCapacity;
            uint overflow;
        } drawArgs;

        layout(set = 0, binding = 6, std430) readonly buffer OutputStatus
        {
            uint overflowFlag;
        } status;

        void main()
        {
            if (status.overflowFlag != 0u)
            {
                drawArgs.vertexCount = 0u;
                drawArgs.instanceCount = 0u;
                drawArgs.overflow = 1u;
            }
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

        layout(set = 0, binding = 6, std430) buffer OutputStatus
        {
            uint overflowFlag;
        } status;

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
        } params;

        uint sampleIndex(uint x, uint y, uint z)
        {
            return x + params.points * (y + params.points * z);
        }

        float sampleAt(uint x, uint y, uint z)
        {
            return uintBitsToFloat(sourceWords[sampleIndex(x, y, z) * 2u]);
        }

        uint materialAt(uint x, uint y, uint z)
        {
            uint packed = sourceWords[sampleIndex(x, y, z) * 2u + 1u];
            uint material = packed & 65535u;
            uint flags = packed & 0xffff0000u;
            if (material != 0u)
                return packed;

            // No explicit material override: resolve the procedural material,
            // while preserving flags that may have been stored independently.
            float spacing = uintBitsToFloat(params.spacingBits);
            float localX = float(int(params.minX) + int(x) - 1) * spacing;
            float localY = float(int(params.minY) + int(y) - 1) * spacing;
            float localZ = float(int(params.minZ) + int(z) - 1) * spacing;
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

        void createVertex(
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

            // Canonicalize each lattice edge so adjacent cells evaluate shared
            // vertices with the same endpoint order and floating-point operations.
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

        void writeVertex(uint vertex, vec3 position, vec3 normal, uint material)
        {
            uint dst = vertex * 7u;
            outputWords[dst + 0u] = floatBitsToUint(position.x);
            outputWords[dst + 1u] = floatBitsToUint(position.y);
            outputWords[dst + 2u] = floatBitsToUint(position.z);
            outputWords[dst + 3u] = floatBitsToUint(normal.x);
            outputWords[dst + 4u] = floatBitsToUint(normal.y);
            outputWords[dst + 5u] = floatBitsToUint(normal.z);
            outputWords[dst + 6u] = material;
        }

        void main()
        {
            uint index = gl_GlobalInvocationID.x;
            uint cellCount = params.cells * params.cells * params.cells;
            if (index >= cellCount)
                return;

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
            uint triangleCount = geometryCounts & 15u;
            if (triangleCount == 0u)
                return;

            uint material = 1u;
            for (uint corner = 0u; corner < 8u; corner++)
            {
                if (cornerDensity[corner] >= 0.0)
                    continue;
                uint sx = baseX + (corner & 1u);
                uint sy = baseY + ((corner >> 1u) & 1u);
                uint sz = baseZ + ((corner >> 2u) & 1u);
                uint packed = materialAt(sx, sy, sz);
                material = (packed & 65535u) == 0u ? 1u : packed;
                break;
            }

            for (uint triangle = 0u; triangle < triangleCount; triangle++)
            {
                uint vIndex0 = lookupWords[cellOffset + 1u + triangle * 3u];
                uint vIndex1 = lookupWords[cellOffset + 2u + triangle * 3u];
                uint vIndex2 = lookupWords[cellOffset + 3u + triangle * 3u];

                vec3 p0, p1, p2;
                vec3 n0, n1, n2;
                uint vertexOffset = 512u + caseCode * 12u;
                createVertex(x, y, z, lookupWords[vertexOffset + vIndex0], cornerDensity, p0, n0);
                createVertex(x, y, z, lookupWords[vertexOffset + vIndex1], cornerDensity, p1, n1);
                createVertex(x, y, z, lookupWords[vertexOffset + vIndex2], cornerDensity, p2, n2);

                vec3 area = cross(p1 - p0, p2 - p0);
                if (dot(area, area) < 1e-12)
                    continue;

                uint firstVertex = atomicAdd(drawArgs.vertexCount, 3u);
                if (firstVertex + 3u > min(drawArgs.vertexCapacity, params.outputCapacity))
                {
                    atomicOr(drawArgs.overflow, 1u);
                    atomicOr(status.overflowFlag, 1u);
                    atomicExchange(drawArgs.vertexCount, 0u);
                    atomicExchange(drawArgs.instanceCount, 0u);
                    continue;
                }

                writeVertex(firstVertex + 0u, p0, n0, material);
                writeVertex(firstVertex + 1u, p1, n1, material);
                writeVertex(firstVertex + 2u, p2, n2, material);
            }
        }
        """u8;
}

internal sealed class TerrainGpuRegularMesh
{
    private readonly TerrainGpuBufferArena _arena;
    private int _inputsReleased;
    private int _released;
    private int _ready;
    private readonly bool _ownsEditOverridesSlice;

    public TerrainGpuBufferArena.BufferSlice SamplesSlice { get; }
    public TerrainGpuBufferArena.BufferSlice EditOverridesSlice { get; }
    public bool HasEditOverrides => _ownsEditOverridesSlice;
    public TerrainGpuBufferArena.BufferSlice VertexSlice { get; private set; }
    public TerrainGpuBufferArena.BufferSlice IndirectSlice { get; private set; }
    public int VertexCapacity { get; private set; }
    public int ActiveCellCount { get; private set; }
    public int CpuTriangleCount { get; }
    public int TriangleCount { get; private set; }
    public bool HasCpuCountReference { get; }
    public bool IsEmpty { get; private set; }
    public bool IsReady =>
        Volatile.Read(ref _ready) != 0 &&
        !IsReleased &&
        VertexCapacity > 0 &&
        VertexSlice.Segment is not null &&
        IndirectSlice.Segment is not null;
    public bool NeedsGpuSdf => EvaluateProceduralSdfOnGpu;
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
        TerrainGpuBufferArena.BufferSlice samplesSlice,
        TerrainGpuBufferArena.BufferSlice editOverridesSlice,
        bool ownsEditOverridesSlice,
        TerrainGpuBufferArena.BufferSlice vertexSlice,
        TerrainGpuBufferArena.BufferSlice indirectSlice,
        int vertexCapacity,
        int activeCellCount,
        int cpuTriangleCount,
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
        SamplesSlice = samplesSlice;
        EditOverridesSlice = editOverridesSlice;
        _ownsEditOverridesSlice = ownsEditOverridesSlice;
        VertexSlice = vertexSlice;
        IndirectSlice = indirectSlice;
        VertexCapacity = vertexCapacity;
        ActiveCellCount = activeCellCount;
        CpuTriangleCount = cpuTriangleCount;
        TriangleCount = cpuTriangleCount;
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

    public void MarkReady() =>
        Volatile.Write(ref _ready, 1);

    public void Retire() => IsRetired = true;

    public void MarkComputeUsed(int frameIndex, long serial)
    {
        if (frameIndex == 0)
            LastUsedSerial0 = serial;
        else
            LastUsedSerial1 = serial;
    }

    public void ReleaseInputs()
    {
        if (Interlocked.Exchange(ref _inputsReleased, 1) != 0)
            return;

        _arena.Free(SamplesSlice);
        if (_ownsEditOverridesSlice)
            _arena.Free(EditOverridesSlice);
    }

    public void ReleaseAll()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0)
            return;

        ReleaseInputs();
        _arena.Free(VertexSlice);
        _arena.Free(IndirectSlice);
    }
}
