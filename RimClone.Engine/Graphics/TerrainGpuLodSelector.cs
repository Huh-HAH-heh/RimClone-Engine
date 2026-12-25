using System.Numerics;
using System.Runtime.InteropServices;
using System.Diagnostics;

using Brutal;
using Brutal.ShaderCApi;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;

using RimClone.Engine.Diagnostics;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.Graphics;

/// <summary>
/// GPU-owned camera LOD selection over an immutable full-world octree.
/// Camera updates never walk nodes on the CPU: compute passes classify splits,
/// iteratively balance neighbours, emit transition masks and compact a bounded
/// priority queue of source-page work requests.
/// </summary>
internal sealed unsafe class TerrainGpuLodSelector : IDisposable
{
    private const int BindingCount = 8;
    private const int PushConstantWords = 24;
    private const int ControlWords = 25;
    private const int RecordWords = 7;
    private const int PriorityBinCount = 16;
    private const int PriorityBinCapacity = 256;
    private const int PriorityQueueWords =
        PriorityBinCount * PriorityBinCapacity * RecordWords;
    private const int MaximumNodeCount = 262_144;
    private const int MaximumReadbackWords =
        ControlWords + MaximumNodeCount * RecordWords + PriorityQueueWords;
    private const int WorkgroupSize = 64;

    private sealed class FrameSlot
    {
        public VkBuffer ReadbackBuffer;
        public VmaAllocation ReadbackAllocation;
        public VmaAllocationInfo ReadbackInfo;
        public bool HasPendingReadback;
        public long PendingSerial;
        public long SourceVersion;
        public int MaximumLod;
        public int NodeCount;
        public int RootCount;
        public int PriorityOffsetWords;
        public int ReadbackWords;
        public bool CoarseBootstrap;
    }

    private sealed class HierarchyState
    {
        public required TerrainGpuLodHierarchyData Data { get; init; }
        public required TerrainGpuBufferArena.BufferSlice Nodes { get; init; }
        public required TerrainGpuBufferArena.BufferSlice BaseSplit { get; init; }
        public required TerrainGpuBufferArena.BufferSlice BalanceA { get; init; }
        public required TerrainGpuBufferArena.BufferSlice BalanceB { get; init; }
        public required TerrainGpuBufferArena.BufferSlice PreviousSplit { get; init; }
        public required TerrainGpuBufferArena.BufferSlice SelectedLeaves { get; init; }
        public required TerrainGpuBufferArena.BufferSlice Control { get; init; }
        public required TerrainGpuBufferArena.BufferSlice PriorityRequests { get; init; }
        public required DescriptorPoolEx DescriptorPool { get; init; }
        public required VkDescriptorSet DescriptorSet { get; init; }
        public long LastUsedSerial0;
        public long LastUsedSerial1;
    }

    private readonly DeviceEx _device;
    private readonly VmaAllocator _allocator;
    private readonly TerrainGpuBufferArena _arena;
    private readonly FrameSlot[] _frames = [new(), new()];
    private readonly Queue<HierarchyState> _retiredHierarchies = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<TerrainGpuLodSelectionResult> _completed = new();

    private DescriptorSetLayoutEx? _descriptorSetLayout;
    private VkPipelineLayout _pipelineLayout;
    private VkPipeline _pipeline;
    private HierarchyState? _hierarchy;
    private long _completedSerial0;
    private long _completedSerial1;
    private Vector3 _lastCameraPosition;
    private int _lastViewportHeight;
    private float _lastVerticalFov;
    private float _lastTargetError;
    private int _lastMaximumLod = -1;
    private long _lastSourceVersion = -1;
    private long _lastRequestTimestamp;
    private bool _lastBootstrap;
    private bool _hasCamera;
    private bool _prepared;
    private int _preparedFrameIndex;
    private Vector3 _preparedCameraPosition;
    private int _preparedViewportHeight;
    private float _preparedVerticalFov;
    private float _preparedTargetError;
    private int _preparedMaximumLod;
    private bool _preparedBootstrap;
    private bool _disposed;

    public TerrainGpuLodSelector(
        DeviceEx device,
        VmaAllocator allocator,
        TerrainGpuBufferArena arena)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(allocator);
        ArgumentNullException.ThrowIfNull(arena);
        _device = device;
        _allocator = allocator;
        _arena = arena;

        try
        {
            CreateDescriptorLayout();
            CreatePipelineLayout();
            CreatePipeline();
            foreach (FrameSlot slot in _frames)
                CreateReadbackBuffer(slot);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public long SourceVersion => _hierarchy?.Data.SourceVersion ?? -1;

    public void SetHierarchy(TerrainGpuLodHierarchyData data)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(data);
        if (data.Nodes.Length == 0 ||
            data.Nodes.Length > MaximumNodeCount)
            throw new InvalidOperationException(
                $"GPU LOD octree has {data.Nodes.Length} nodes; supported range is 1..{MaximumNodeCount}.");

        if (_hierarchy is HierarchyState current &&
            current.Data.SourceVersion == data.SourceVersion &&
            current.Data.MaximumLod == data.MaximumLod &&
            current.Data.Nodes.Length == data.Nodes.Length)
            return;

        HierarchyState next = CreateHierarchyState(data);
        if (_hierarchy is not null)
            _retiredHierarchies.Enqueue(_hierarchy);
        _hierarchy = next;
        _hasCamera = false;
        _lastRequestTimestamp = 0;
        TerrainDiagnostics.Gpu(
            $"GPU_LOD_HIERARCHY_UPLOADED version={data.SourceVersion} " +
            $"roots={data.RootCount} nodes={data.Nodes.Length} " +
            $"grid={data.RootsX}x{data.RootsY}x{data.RootsZ} maxLod={data.MaximumLod}");
    }

    public bool PrepareFrame(
        int frameIndex,
        Vector3 cameraPosition,
        int viewportHeight,
        float verticalFovRadians,
        float targetErrorPixels,
        int maximumLod,
        bool coarseBootstrap,
        long sourceVersion)
    {
        _prepared = false;
        if (_disposed ||
            _hierarchy is not HierarchyState state ||
            state.Data.SourceVersion != sourceVersion ||
            state.Data.MaximumLod != maximumLod)
            return false;

        if (!IsFinite(cameraPosition) ||
            viewportHeight <= 0 ||
            !float.IsFinite(verticalFovRadians) ||
            verticalFovRadians <= 0f ||
            verticalFovRadians >= MathF.PI ||
            !float.IsFinite(targetErrorPixels) ||
            targetErrorPixels <= 0f)
            return false;

        long now = Stopwatch.GetTimestamp();
        bool cameraMoved = !_hasCamera ||
            Vector3.DistanceSquared(cameraPosition, _lastCameraPosition) >= 1f;
        bool projectionChanged = !_hasCamera ||
            viewportHeight != _lastViewportHeight ||
            MathF.Abs(verticalFovRadians - _lastVerticalFov) > 1e-4f ||
            MathF.Abs(targetErrorPixels - _lastTargetError) > 1e-4f;
        bool configurationChanged =
            !_hasCamera ||
            maximumLod != _lastMaximumLod ||
            sourceVersion != _lastSourceVersion ||
            coarseBootstrap != _lastBootstrap;
        bool intervalElapsed = _lastRequestTimestamp == 0 ||
            Stopwatch.GetElapsedTime(_lastRequestTimestamp).TotalMilliseconds >= 100d;

        if (!cameraMoved && !projectionChanged && !configurationChanged)
            return false;
        if (!configurationChanged && !projectionChanged &&
            !intervalElapsed && cameraMoved)
            return false;

        FrameSlot slot = _frames[frameIndex];
        if (slot.HasPendingReadback)
            throw new InvalidOperationException(
                $"GPU LOD frame slot {frameIndex} was reused before its selection readback completed.");

        _prepared = true;
        _preparedFrameIndex = frameIndex;
        _preparedCameraPosition = cameraPosition;
        _preparedViewportHeight = viewportHeight;
        _preparedVerticalFov = verticalFovRadians;
        _preparedTargetError = targetErrorPixels;
        _preparedMaximumLod = maximumLod;
        _preparedBootstrap = coarseBootstrap;

        _lastCameraPosition = cameraPosition;
        _lastViewportHeight = viewportHeight;
        _lastVerticalFov = verticalFovRadians;
        _lastTargetError = targetErrorPixels;
        _lastMaximumLod = maximumLod;
        _lastSourceVersion = sourceVersion;
        _lastBootstrap = coarseBootstrap;
        _lastRequestTimestamp = now;
        _hasCamera = true;
        return true;
    }

    public bool Record(
        CommandBuffer commandBuffer,
        int frameIndex,
        long frameSerial)
    {
        if (_disposed || !_prepared || frameIndex != _preparedFrameIndex ||
            _hierarchy is not HierarchyState state)
            return false;

        FrameSlot slot = _frames[frameIndex];
        if (slot.HasPendingReadback)
            throw new InvalidOperationException("GPU LOD readback slot is still pending.");

        // These fills are recorded in the same graphics command buffer as the
        // selector dispatches, so there is no cross-queue state reset or wait.
        RecordFill(commandBuffer, state.Control);
        RecordFill(commandBuffer, state.BaseSplit);
        RecordFill(commandBuffer, state.BalanceA);
        RecordFill(commandBuffer, state.BalanceB);
        VkMemoryBarrier resetReady = new()
        {
            SrcAccessMask = VkAccessFlags.TransferWriteBit,
            DstAccessMask = VkAccessFlags.ShaderReadBit | VkAccessFlags.ShaderWriteBit
        };
        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.TransferBit,
            VkPipelineStageFlags.ComputeShaderBit,
            VkDependencyFlags.None,
            [resetReady],
            [],
            []);

        Span<VkDescriptorSet> sets = stackalloc VkDescriptorSet[1]
        {
            state.DescriptorSet
        };
        commandBuffer.BindPipeline(VkPipelineBindPoint.Compute, _pipeline);
        commandBuffer.BindDescriptorSets(
            VkPipelineBindPoint.Compute,
            _pipelineLayout,
            0,
            sets,
            Span<ByteSize32>.Empty);

        int nodeCount = state.Data.Nodes.Length;
        int groups = (nodeCount + WorkgroupSize - 1) / WorkgroupSize;

        // Split decisions are top-down. Parent decisions are visible to
        // child levels through a compute barrier; hidden descendants do not
        // acquire stale hysteresis state while an ancestor remains coarse.
        for (uint depth = 0; depth <= (uint)state.Data.MaximumLod; depth++)
        {
            PushConstants(commandBuffer, state, phase: 0, balanceParity: depth);
            commandBuffer.Dispatch(groups, 1, 1);
            RecordComputeBarrier(commandBuffer);
        }

        uint balanceParity = 0u;
        for (int iteration = 0; iteration < state.Data.MaximumLod; iteration++)
        {
            TerrainGpuBufferArena.BufferSlice destination =
                balanceParity == 0u ? state.BalanceB : state.BalanceA;
            RecordFill(commandBuffer, destination);
            VkMemoryBarrier balanceResetReady = new()
            {
                SrcAccessMask = VkAccessFlags.TransferWriteBit,
                DstAccessMask = VkAccessFlags.ShaderReadBit | VkAccessFlags.ShaderWriteBit
            };
            commandBuffer.PipelineBarrier(
                VkPipelineStageFlags.TransferBit,
                VkPipelineStageFlags.ComputeShaderBit,
                VkDependencyFlags.None,
                [balanceResetReady],
                [],
                []);

            PushConstants(commandBuffer, state, phase: 1, balanceParity);
            commandBuffer.Dispatch(groups, 1, 1);
            RecordComputeBarrier(commandBuffer);
            balanceParity ^= 1u;
        }

        PushConstants(commandBuffer, state, phase: 2, balanceParity);
        commandBuffer.Dispatch(groups, 1, 1);
        RecordComputeBarrier(commandBuffer);

        RecordReadback(commandBuffer, state, slot);
        slot.HasPendingReadback = true;
        slot.PendingSerial = frameSerial;
        slot.SourceVersion = state.Data.SourceVersion;
        slot.MaximumLod = state.Data.MaximumLod;
        slot.NodeCount = nodeCount;
        slot.RootCount = state.Data.RootCount;
        slot.PriorityOffsetWords = ControlWords + nodeCount * RecordWords;
        slot.ReadbackWords = slot.PriorityOffsetWords + PriorityQueueWords;
        slot.CoarseBootstrap = _preparedBootstrap;

        if (frameIndex == 0)
            state.LastUsedSerial0 = frameSerial;
        else
            state.LastUsedSerial1 = frameSerial;

        _prepared = false;
        TerrainDiagnostics.Gpu(
            $"GPU_LOD_DISPATCH version={state.Data.SourceVersion} nodes={nodeCount} " +
            $"passes={2 * state.Data.MaximumLod + 2} " +
            $"balanceIterations={state.Data.MaximumLod} bootstrap={_preparedBootstrap}");
        return true;
    }

    public void CompleteFrame(int frameIndex, long completedSerial)
    {
        if (_disposed)
            return;

        if (frameIndex == 0)
            _completedSerial0 = Math.Max(_completedSerial0, completedSerial);
        else
            _completedSerial1 = Math.Max(_completedSerial1, completedSerial);

        FrameSlot slot = _frames[frameIndex];
        if (slot.HasPendingReadback && slot.PendingSerial <= completedSerial)
        {
            VkResult invalidate = _allocator.InvalidateAllocation(
                slot.ReadbackAllocation,
                ByteSize.Zero,
                ByteSize.Of<uint>(slot.ReadbackWords));
            if (invalidate == VkResult.Success)
            {
                ReadOnlySpan<uint> words = new(
                    (void*)slot.ReadbackInfo.PMappedData,
                    slot.ReadbackWords);
                ParseReadback(slot, words);
            }
            else
            {
                TerrainDiagnostics.Gpu(
                    $"GPU_LOD_READBACK_ERROR slot={frameIndex} result={invalidate}");
            }

            slot.HasPendingReadback = false;
        }

        DrainRetiredHierarchies();
    }

    public bool TryDequeue(out TerrainGpuLodSelectionResult result) =>
        _completed.TryDequeue(out result);

    private void ParseReadback(FrameSlot slot, ReadOnlySpan<uint> words)
    {
        if (words.Length < slot.ReadbackWords)
            throw new InvalidOperationException("GPU LOD readback span is truncated.");

        uint rawLeafCount = words[0];
        uint leafOverflow = words[1];
        uint balanceSplits = words[2];
        uint requestOverflow = words[3];
        int leafCount = checked((int)Math.Min(rawLeafCount, (uint)slot.NodeCount));
        if (leafOverflow != 0u || rawLeafCount > (uint)slot.NodeCount)
        {
            TerrainDiagnostics.Gpu(
                $"GPU_LOD_OUTPUT_OVERFLOW nodes={slot.NodeCount} leaves={rawLeafCount}");
            return;
        }

        TerrainLodDrawCommand[] commands = new TerrainLodDrawCommand[leafCount];
        int selectedOffset = ControlWords;
        int lod0 = 0, lod1 = 0, lod2 = 0, lod3 = 0;
        for (int i = 0; i < leafCount; i++)
        {
            int offset = selectedOffset + i * RecordWords;
            int lod = checked((int)words[offset + 1]);
            var node = new TerrainLodNodeKey(
                lod,
                unchecked((int)words[offset + 2]),
                unchecked((int)words[offset + 3]),
                unchecked((int)words[offset + 4]));
            byte mask = checked((byte)(words[offset + 5] & 0x3Fu));
            commands[i] = new TerrainLodDrawCommand(node, mask);
            switch (lod)
            {
                case 0: lod0++; break;
                case 1: lod1++; break;
                case 2: lod2++; break;
                case 3: lod3++; break;
            }
        }

        var priorityCommands = new List<TerrainLodDrawCommand>(
            PriorityBinCount * PriorityBinCapacity);
        for (int bucket = PriorityBinCount - 1; bucket >= 0; bucket--)
        {
            int count = checked((int)Math.Min(
                words[4 + bucket],
                PriorityBinCapacity));
            int bucketOffset = slot.PriorityOffsetWords +
                bucket * PriorityBinCapacity * RecordWords;
            for (int i = 0; i < count; i++)
            {
                int offset = bucketOffset + i * RecordWords;
                int lod = checked((int)words[offset + 1]);
                priorityCommands.Add(new TerrainLodDrawCommand(
                    new TerrainLodNodeKey(
                        lod,
                        unchecked((int)words[offset + 2]),
                        unchecked((int)words[offset + 3]),
                        unchecked((int)words[offset + 4])),
                    checked((byte)(words[offset + 5] & 0x3Fu))));
            }
        }

        float maximumProjectedError =
            BitConverter.UInt32BitsToSingle(words[20]);
        if (!float.IsFinite(maximumProjectedError) || maximumProjectedError < 0f)
            maximumProjectedError = 0f;

        var statistics = new TerrainLodSelectionStatistics(
            RootCount: slot.RootCount,
            LeafCount: leafCount,
            BalancedSplits: checked((int)balanceSplits),
            Lod0: lod0,
            Lod1: lod1,
            Lod2: lod2,
            Lod3: lod3,
            MaximumProjectedErrorPixels: maximumProjectedError)
        {
            EvaluatedNodes = slot.NodeCount,
            FeatureSplitNodes = 0,
            ProjectionSplitNodes = 0,
            TopologySplitNodes = 0,
            CameraCandidateNodes = priorityCommands.Count
        };

        _completed.Enqueue(new TerrainGpuLodSelectionResult(
            slot.SourceVersion,
            slot.MaximumLod,
            commands,
            priorityCommands.ToArray(),
            statistics,
            slot.CoarseBootstrap));

        TerrainDiagnostics.Gpu(
            $"GPU_LOD_RESULT version={slot.SourceVersion} leaves={leafCount} " +
            $"balanceSplits={balanceSplits} priorityRequests={priorityCommands.Count} " +
            $"requestOverflow={requestOverflow} lod={lod0}/{lod1}/{lod2}/{lod3} " +
            $"maxError={maximumProjectedError:0.###}px");
    }

    private HierarchyState CreateHierarchyState(TerrainGpuLodHierarchyData data)
    {
        int nodes = data.Nodes.Length;
        TerrainGpuBufferArena.BufferSlice nodeSlice = _arena.UploadStorage<TerrainGpuLodNode>(data.Nodes);
        TerrainGpuBufferArena.BufferSlice baseSplit = default;
        TerrainGpuBufferArena.BufferSlice balanceA = default;
        TerrainGpuBufferArena.BufferSlice balanceB = default;
        TerrainGpuBufferArena.BufferSlice previousSplit = default;
        TerrainGpuBufferArena.BufferSlice selected = default;
        TerrainGpuBufferArena.BufferSlice control = default;
        TerrainGpuBufferArena.BufferSlice requests = default;
        DescriptorPoolEx? pool = null;

        try
        {
            ByteSize stateSize = ByteSize.Of<uint>(nodes);
            baseSplit = _arena.AllocateStorage(stateSize);
            balanceA = _arena.AllocateStorage(stateSize);
            balanceB = _arena.AllocateStorage(stateSize);
            previousSplit = _arena.AllocateStorage(stateSize);
            selected = _arena.AllocateStorage(
                ByteSize.Of<uint>(checked(nodes * RecordWords)));
            control = _arena.AllocateStorage(ByteSize.Of<uint>(ControlWords));
            requests = _arena.AllocateStorage(ByteSize.Of<uint>(PriorityQueueWords));

            _arena.FillStorage(baseSplit);
            _arena.FillStorage(balanceA);
            _arena.FillStorage(balanceB);
            _arena.FillStorage(previousSplit);
            _arena.FillStorage(control);
            _arena.FillStorage(requests);

            pool = CreateDescriptorPool();
            VkDescriptorSet set = _device.AllocateDescriptorSet(
                pool, _descriptorSetLayout!);
            UpdateDescriptorSet(
                set, nodeSlice, baseSplit, balanceA, balanceB,
                previousSplit, selected, control, requests);

            return new HierarchyState
            {
                Data = data,
                Nodes = nodeSlice,
                BaseSplit = baseSplit,
                BalanceA = balanceA,
                BalanceB = balanceB,
                PreviousSplit = previousSplit,
                SelectedLeaves = selected,
                Control = control,
                PriorityRequests = requests,
                DescriptorPool = pool,
                DescriptorSet = set
            };
        }
        catch
        {
            pool?.Dispose();
            if (requests.Segment is not null) _arena.Free(requests);
            if (control.Segment is not null) _arena.Free(control);
            if (selected.Segment is not null) _arena.Free(selected);
            if (previousSplit.Segment is not null) _arena.Free(previousSplit);
            if (balanceB.Segment is not null) _arena.Free(balanceB);
            if (balanceA.Segment is not null) _arena.Free(balanceA);
            if (baseSplit.Segment is not null) _arena.Free(baseSplit);
            _arena.FreeAfterUploads(nodeSlice);
            throw;
        }
    }

    private void RecordReadback(
        CommandBuffer commandBuffer,
        HierarchyState state,
        FrameSlot slot)
    {
        ulong controlBytes = checked((ulong)ControlWords * sizeof(uint));
        ulong selectedBytes = checked((ulong)state.Data.Nodes.Length *
            RecordWords * sizeof(uint));
        ulong priorityBytes = checked((ulong)PriorityQueueWords * sizeof(uint));
        ulong priorityOffset = controlBytes + selectedBytes;

        Span<VkBufferMemoryBarrier> gpuWrites = stackalloc VkBufferMemoryBarrier[3]
        {
            new()
            {
                SrcAccessMask = VkAccessFlags.ShaderWriteBit,
                DstAccessMask = VkAccessFlags.TransferReadBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = state.Control.Buffer,
                Offset = state.Control.Offset,
                Size = state.Control.DataSize
            },
            new()
            {
                SrcAccessMask = VkAccessFlags.ShaderWriteBit,
                DstAccessMask = VkAccessFlags.TransferReadBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = state.SelectedLeaves.Buffer,
                Offset = state.SelectedLeaves.Offset,
                Size = state.SelectedLeaves.DataSize
            },
            new()
            {
                SrcAccessMask = VkAccessFlags.ShaderWriteBit,
                DstAccessMask = VkAccessFlags.TransferReadBit,
                SrcQueueFamilyIndex = -1,
                DstQueueFamilyIndex = -1,
                Buffer = state.PriorityRequests.Buffer,
                Offset = state.PriorityRequests.Offset,
                Size = state.PriorityRequests.DataSize
            }
        };
        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.ComputeShaderBit,
            VkPipelineStageFlags.TransferBit,
            VkDependencyFlags.None,
            [],
            gpuWrites,
            []);

        commandBuffer.CopyBuffer(
            state.Control.Buffer,
            slot.ReadbackBuffer,
            new VkBufferCopy
            {
                SrcOffset = state.Control.Offset64,
                DstOffset = new ByteSize64(0UL),
                Size = new ByteSize64(controlBytes)
            });
        commandBuffer.CopyBuffer(
            state.SelectedLeaves.Buffer,
            slot.ReadbackBuffer,
            new VkBufferCopy
            {
                SrcOffset = state.SelectedLeaves.Offset64,
                DstOffset = new ByteSize64(controlBytes),
                Size = new ByteSize64(selectedBytes)
            });
        commandBuffer.CopyBuffer(
            state.PriorityRequests.Buffer,
            slot.ReadbackBuffer,
            new VkBufferCopy
            {
                SrcOffset = state.PriorityRequests.Offset64,
                DstOffset = new ByteSize64(priorityOffset),
                Size = new ByteSize64(priorityBytes)
            });

        VkBufferMemoryBarrier hostReady = new()
        {
            SrcAccessMask = VkAccessFlags.TransferWriteBit,
            DstAccessMask = VkAccessFlags.HostReadBit,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Buffer = slot.ReadbackBuffer,
            Offset = ByteSize.Zero,
            Size = ByteSize.Of<uint>(
                ControlWords +
                state.Data.Nodes.Length * RecordWords +
                PriorityQueueWords)
        };
        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.TransferBit,
            VkPipelineStageFlags.HostBit,
            VkDependencyFlags.None,
            [],
            [hostReady],
            []);
    }

    private void PushConstants(
        CommandBuffer commandBuffer,
        HierarchyState state,
        uint phase,
        uint balanceParity)
    {
        TerrainGpuLodHierarchyData data = state.Data;
        Span<uint> words = stackalloc uint[PushConstantWords];
        words.Clear();
        words[0] = phase;
        words[1] = checked((uint)data.Nodes.Length);
        words[2] = checked((uint)data.RootCount);
        words[3] = checked((uint)data.RootsX);
        words[4] = checked((uint)data.RootsY);
        words[5] = checked((uint)data.RootsZ);
        words[6] = checked((uint)data.NodesPerRoot);
        words[7] = checked((uint)data.ChunkCells);
        words[8] = checked((uint)data.RootSizeCells);
        words[9] = checked((uint)data.WorldWidthCells);
        words[10] = checked((uint)data.WorldHeightCells);
        words[11] = checked((uint)data.WorldDepthCells);
        words[12] = checked((uint)data.MaximumLod);
        words[13] = BitConverter.SingleToUInt32Bits(data.OriginMeters.X);
        words[14] = BitConverter.SingleToUInt32Bits(data.OriginMeters.Y);
        words[15] = BitConverter.SingleToUInt32Bits(data.OriginMeters.Z);
        words[16] = BitConverter.SingleToUInt32Bits(_preparedCameraPosition.X);
        words[17] = BitConverter.SingleToUInt32Bits(_preparedCameraPosition.Y);
        words[18] = BitConverter.SingleToUInt32Bits(_preparedCameraPosition.Z);
        words[19] = BitConverter.SingleToUInt32Bits(TerrainGrid.SampleSpacingMeters);
        float inverseProjection = _preparedViewportHeight /
            (2f * MathF.Tan(_preparedVerticalFov * 0.5f));
        words[20] = BitConverter.SingleToUInt32Bits(inverseProjection);
        words[21] = BitConverter.SingleToUInt32Bits(_preparedTargetError);
        words[22] = _preparedBootstrap ? 1u : 0u;
        words[23] = balanceParity;

        commandBuffer.PushConstants(
            _pipelineLayout,
            VkShaderStageFlags.ComputeBit,
            0,
            MemoryMarshal.AsBytes(words));
    }

    private static void RecordFill(
        CommandBuffer commandBuffer,
        TerrainGpuBufferArena.BufferSlice slice)
    {
        commandBuffer.PInvoke.vkCmdFillBuffer.Invoke(
            commandBuffer.Handle,
            slice.Buffer,
            slice.Offset64,
            new ByteSize64((ulong)slice.DataSize.Bytes),
            0);
    }

    private static void RecordComputeBarrier(CommandBuffer commandBuffer)
    {
        VkMemoryBarrier barrier = new()
        {
            SrcAccessMask = VkAccessFlags.ShaderWriteBit,
            DstAccessMask = VkAccessFlags.ShaderReadBit | VkAccessFlags.ShaderWriteBit
        };
        commandBuffer.PipelineBarrier(
            VkPipelineStageFlags.ComputeShaderBit,
            VkPipelineStageFlags.ComputeShaderBit,
            VkDependencyFlags.None,
            [barrier],
            [],
            []);
    }

    private void CreateDescriptorLayout()
    {
        Span<VkDescriptorSetLayoutBinding> bindings =
            stackalloc VkDescriptorSetLayoutBinding[BindingCount];
        for (int i = 0; i < bindings.Length; i++)
        {
            bindings[i] = new VkDescriptorSetLayoutBinding
            {
                Binding = checked((uint)i),
                DescriptorType = VkDescriptorType.StorageBuffer,
                DescriptorCount = 1,
                StageFlags = VkShaderStageFlags.ComputeBit
            };
        }

        _descriptorSetLayout = _device.CreateDescriptorSetLayout(
            new DescriptorSetLayoutEx.CreateInfo { Bindings = bindings },
            null);
    }

    private void CreatePipelineLayout()
    {
        Span<VkDescriptorSetLayout> layouts = stackalloc VkDescriptorSetLayout[1]
        {
            _descriptorSetLayout!.Handle
        };
        Span<VkPushConstantRange> ranges = stackalloc VkPushConstantRange[1]
        {
            new()
            {
                StageFlags = VkShaderStageFlags.ComputeBit,
                Offset = (ByteSize32)0,
                Size = (ByteSize32)(sizeof(uint) * PushConstantWords)
            }
        };
        _pipelineLayout = _device.CreatePipelineLayout(layouts, ranges, null);
    }

    private void CreatePipeline()
    {
        using var compiler = ShaderC.CreateCompiler();
        using var options = ShaderC.CreateCompilerOptions();
        using var spirv = compiler.Compile(
            TerrainGpuLodSelectionShader.Source,
            ShaderKind.ComputeShader,
            "terrain-gpu-lod-selection"u8,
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

    private DescriptorPoolEx CreateDescriptorPool()
    {
        Span<VkDescriptorPoolSize> sizes = stackalloc VkDescriptorPoolSize[1]
        {
            new()
            {
                Type = VkDescriptorType.StorageBuffer,
                DescriptorCount = BindingCount
            }
        };
        DescriptorPoolEx.CreateInfo createInfo = new()
        {
            MaxSets = 1,
            PoolSizes = sizes
        };
        return _device.CreateDescriptorPool(createInfo, null);
    }

    private void UpdateDescriptorSet(
        VkDescriptorSet descriptorSet,
        TerrainGpuBufferArena.BufferSlice nodes,
        TerrainGpuBufferArena.BufferSlice baseSplit,
        TerrainGpuBufferArena.BufferSlice balanceA,
        TerrainGpuBufferArena.BufferSlice balanceB,
        TerrainGpuBufferArena.BufferSlice previousSplit,
        TerrainGpuBufferArena.BufferSlice selected,
        TerrainGpuBufferArena.BufferSlice control,
        TerrainGpuBufferArena.BufferSlice requests)
    {
        Span<VkDescriptorBufferInfo> buffers = stackalloc VkDescriptorBufferInfo[BindingCount]
        {
            ToDescriptor(nodes),
            ToDescriptor(baseSplit),
            ToDescriptor(balanceA),
            ToDescriptor(balanceB),
            ToDescriptor(previousSplit),
            ToDescriptor(selected),
            ToDescriptor(control),
            ToDescriptor(requests)
        };
        Span<VkWriteDescriptorSet> writes = stackalloc VkWriteDescriptorSet[BindingCount];
        fixed (VkDescriptorBufferInfo* infos = buffers)
        {
            for (int i = 0; i < writes.Length; i++)
            {
                writes[i] = new VkWriteDescriptorSet
                {
                    DstSet = descriptorSet,
                    DstBinding = checked((uint)i),
                    DescriptorCount = 1,
                    DescriptorType = VkDescriptorType.StorageBuffer,
                    BufferInfo = infos + i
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

    private void CreateReadbackBuffer(FrameSlot slot)
    {
        VkResult result = _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = ByteSize.Of<uint>(MaximumReadbackWords),
                Usage = VkBufferUsageFlags.TransferDstBit
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags = VmaAllocationCreateFlags.HostAccessRandomBit |
                    VmaAllocationCreateFlags.MappedBit
            },
            out slot.ReadbackBuffer,
            out slot.ReadbackAllocation,
            out slot.ReadbackInfo);
        if (result != VkResult.Success)
            throw new InvalidOperationException(
                $"VMA GPU LOD readback allocation failed: {result}.");
        if (slot.ReadbackInfo.PMappedData.IsNull())
        {
            _allocator.DestroyBuffer(slot.ReadbackBuffer, slot.ReadbackAllocation);
            slot.ReadbackBuffer = default;
            slot.ReadbackAllocation = default;
            slot.ReadbackInfo = default;
            throw new InvalidOperationException(
                "VMA returned a non-mapped GPU LOD readback buffer.");
        }
    }

    private void DrainRetiredHierarchies()
    {
        if (_arena.PendingCopies != 0)
            return;

        int count = _retiredHierarchies.Count;
        while (count-- > 0 && _retiredHierarchies.TryDequeue(out HierarchyState? state))
        {
            if (state.LastUsedSerial0 > _completedSerial0 ||
                state.LastUsedSerial1 > _completedSerial1)
            {
                _retiredHierarchies.Enqueue(state);
                continue;
            }
            DisposeHierarchyState(state);
        }
    }

    private void DisposeHierarchyState(HierarchyState state)
    {
        state.DescriptorPool.Dispose();
        _arena.Free(state.PriorityRequests);
        _arena.Free(state.Control);
        _arena.Free(state.SelectedLeaves);
        _arena.Free(state.PreviousSplit);
        _arena.Free(state.BalanceB);
        _arena.Free(state.BalanceA);
        _arena.Free(state.BaseSplit);
        _arena.Free(state.Nodes);
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) &&
        float.IsFinite(value.Y) &&
        float.IsFinite(value.Z);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_hierarchy is not null)
        {
            DisposeHierarchyState(_hierarchy);
            _hierarchy = null;
        }
        while (_retiredHierarchies.TryDequeue(out HierarchyState? state))
            DisposeHierarchyState(state);

        foreach (FrameSlot slot in _frames)
        {
            if (!slot.ReadbackBuffer.IsNull())
            {
                _allocator.DestroyBuffer(slot.ReadbackBuffer, slot.ReadbackAllocation);
                slot.ReadbackBuffer = default;
                slot.ReadbackAllocation = default;
                slot.ReadbackInfo = default;
            }
        }

        if (!_pipeline.IsNull())
            _device.DestroyPipeline(_pipeline, null);
        if (!_pipelineLayout.IsNull())
            _device.DestroyPipelineLayout(_pipelineLayout, null);
        _descriptorSetLayout?.Dispose();
        _descriptorSetLayout = null;
        while (_completed.TryDequeue(out _)) { }
    }
}
