using System.Diagnostics;
using System.Numerics;
using RimClone.Engine.Diagnostics;

namespace RimClone.Engine.Terrain;

/// <summary>
/// Main-thread coordinator for asynchronous LOD selection and mesh publication.
/// The selector owns its state on a background thread; this class only submits
/// immutable requests and applies completed selections on the render thread.
/// </summary>
internal readonly record struct TerrainLodCachedGeometry(
    bool HasSurface,
    ulong GeometryHash,
    TerrainChunkCoord RendererKey,
    int VertexCount,
    int TriangleCount,
    long SourceVersion);

internal sealed class TerrainLodBuildCoordinator : IAsyncDisposable
{
    private static readonly HashSet<TerrainLodDrawCommand> EmptyDesiredSet = new();
    private readonly TerrainLodSelectionWorker _selectionWorker;
    private readonly TerrainLodMeshWorkerPool _workers;
    private readonly int _chunkCells;
    private readonly Dictionary<TerrainLodDrawCommand, TerrainLodCachedGeometry> _packetCache = new();
    private readonly Queue<TerrainLodDrawCommand[]> _pendingCachePrune = new();
    private readonly Queue<TerrainLodDrawCommand> _urgentEditQueue = new();
    private readonly HashSet<TerrainLodDrawCommand> _urgentEditSet = new();
    private readonly List<TerrainLodDrawCommand> _affectedMissingCommands = new(128);
    private readonly Queue<TerrainLodDrawCommand> _retryQueue = new();
    private readonly HashSet<TerrainLodDrawCommand> _retrySet = new();
    private readonly Dictionary<TerrainLodDrawCommand, int> _retryAttempts = new();
    private readonly Dictionary<TerrainLodNodeKey, TerrainLodCachedGeometry> _previousPatchGeometry = new();
    private readonly List<TerrainLodNodeKey> _stalePatchNodes = new(128);
    private IReadOnlyDictionary<TerrainChunkCoord, ulong>? _activeGeometryAtEdit;
    private readonly HashSet<(long SourceVersion, TerrainLodDrawCommand Command)> _inFlight = new();
    private TerrainLodSelectionSnapshot? _meshSourceSnapshot;
    private HashSet<TerrainLodDrawCommand> _desiredSet = new();
    private TerrainLodDrawCommand[] _commands = [];
    private readonly List<TerrainLodDrawCommand> _captureCommands = new(256);
    private readonly List<TerrainLodDrawCommand> _priorityCommandScratch = new(4096);
    private readonly HashSet<TerrainLodDrawCommand> _priorityCommandSet = new();
    private TerrainSampleBounds _pendingEditBounds = TerrainSampleBounds.Empty;
    private bool _pendingEditCanPatch;
    private int _nextCommand;
    private int _pendingCachePruneIndex;
    private int _missingPackets;
    private readonly HashSet<TerrainLodDrawCommand> _missingSet = new();
    private long _meshGenerationSourceVersion = -1;
    private ulong _selectionSignature;
    private int _packetGeneration;
    private int _maximumLod;
    private int _selectedMaximumLod = -1;
    private long _selectionRevision;
    private long _selectedSourceVersion = -1;
    private long _requestGeneration;
    private long _appliedGeneration;
    private long _lastRequestTimestamp;
    private long _lastRequestedSourceVersion = -1;
    private int _lastRequestedMaximumLod = -1;
    private TerrainLodCamera _lastRequestedCamera;
    private bool _hasRequestedCamera;
    private bool _lastRequestedCoarseBootstrap;

    public TerrainLodSelectionStatistics Statistics { get; private set; }
    public long SelectionRevision => _selectionRevision;
    public long SelectedSourceVersion => _selectedSourceVersion;
    public int PacketGeneration => _packetGeneration & 0x3FFF;
    public long SelectionWorkerRuns => _selectionWorker.Runs;
    public double LastSelectionMilliseconds => _selectionWorker.LastSelectionMilliseconds;
    public int DesiredChunkCount => _commands.Length;
    public int MaximumLod => _maximumLod;
    public TerrainLodDrawCommand[] Commands => _commands;
    public bool IsReady =>
        _selectedSourceVersion >= 0 &&
        _selectedMaximumLod == _maximumLod &&
        _missingPackets == 0;
    public int MissingPacketCount => _missingPackets;
    public int PendingCaptureCount => MissingPacketCount;
    public int RegularCaptureBacklogCount => Math.Max(0, _captureCommands.Count - _nextCommand);
    public int UrgentCaptureBacklogCount => _urgentEditQueue.Count;
    public int RetryCaptureBacklogCount => _retryQueue.Count;
    public int QueuedRequestCount => _workers.PendingCount;
    public int InFlightCount => _inFlight.Count;
    public int WorkerCount => _workers.WorkerCount;
    public Exception? LastBuildError { get; private set; }
    public string? LastBuildErrorMessage => LastBuildError?.Message;

    public TerrainLodBuildCoordinator(
        int chunkCells = 32,
        int maximumLod = 3,
        int workerCount = 4,
        int queueCapacity = 32,
        ulong worldBakeFingerprint = 0)
    {
        _chunkCells = chunkCells;
        _maximumLod = Math.Clamp(maximumLod, 0, 3);
        _selectionWorker = new TerrainLodSelectionWorker(chunkCells);
        _workers = new TerrainLodMeshWorkerPool(
            workerCount, queueCapacity, chunkCells, worldBakeFingerprint);
    }

    public bool RequestCpuRebuild(
        TerrainLodNodeKey node,
        byte transitionMask)
    {
        TerrainLodDrawCommand command = default;
        bool found = false;
        foreach (TerrainLodDrawCommand candidate in _commands)
        {
            if (candidate.Node != node || candidate.TransitionMask != transitionMask)
                continue;

            command = candidate;
            found = true;
            break;
        }

        if (!found || !_desiredSet.Contains(command))
            return false;

        // A terminal GPU-SDF failure switches future captures to the proven
        // CPU Transvoxel path. Existing GPU chunks remain drawable until replaced.
        TerrainGpuSourceSampleBlock.DisableProceduralSdf();
        TerrainGpuSourceSampleBlock.DisableMesh();
        TerrainGpuSourceSampleBlock.DisableClassifier();

        _packetCache.Remove(command);
        _previousPatchGeometry.Remove(node);
        _retryAttempts.Remove(command);
        if (_missingSet.Add(command))
            _missingPackets++;

        RebuildCaptureQueue();
        _workers.SetActiveGeneration(_selectedSourceVersion, _desiredSet);
        LastBuildError = null;
        TerrainDiagnostics.Meshing(
            $"LOD_GPU_FALLBACK_QUEUED node={node} mask={transitionMask} " +
            $"version={_selectedSourceVersion} missing={_missingPackets} backend=cpu-transvoxel");
        return true;
    }

    public void SetMaximumLod(int maximumLod)
    {
        if (maximumLod is < 0 or > 3)
            throw new ArgumentOutOfRangeException(nameof(maximumLod));
        if (_maximumLod == maximumLod)
            return;

        _maximumLod = maximumLod;
        _captureCommands.Clear();
        _nextCommand = 0;
        _missingPackets = 0;
        _missingSet.Clear();
        // Keep the current GPU coverage visible, but stop stale mesh jobs from
        // starting while the replacement topology is selected in the background.
        _workers.SetActiveGeneration(_selectedSourceVersion, EmptyDesiredSet);
        _lastRequestedMaximumLod = -1;
    }

    /// <summary>
    /// Coalesces edited source bounds and schedules a local selector pass. The
    /// resulting topology determines which cached mesh nodes actually need rebuilding.
    /// </summary>
    public void InvalidateBounds(
        in TerrainSampleBounds changedBounds,
        long sourceVersion,
        IReadOnlyDictionary<TerrainChunkCoord, ulong> activeGeometry)
    {
        if (changedBounds.IsEmpty)
            return;

        if (_pendingEditBounds.IsEmpty)
            _pendingEditCanPatch = _selectedSourceVersion >= 0;

        _pendingEditBounds = Merge(_pendingEditBounds, changedBounds);
        _meshGenerationSourceVersion = sourceVersion;
        _activeGeometryAtEdit = activeGeometry;

        // Invalidate old-version jobs immediately, but keep their active geometry
        // visible until the localized replacement set is ready.
        _workers.SetActiveGeneration(sourceVersion, _desiredSet);

        TerrainDiagnostics.Meshing(
            $"LOD_EDIT_QUEUED version={sourceVersion} bounds={changedBounds} " +
            $"merged={_pendingEditBounds} localSelection={_pendingEditCanPatch} " +
            $"activeNodes={_commands.Length} cached={_packetCache.Count}");
    }

    private static TerrainSampleBounds Merge(
        in TerrainSampleBounds a,
        in TerrainSampleBounds b) =>
        a.IsEmpty ? b :
        b.IsEmpty ? a :
        new TerrainSampleBounds(
            Math.Min(a.MinX, b.MinX),
            Math.Min(a.MinY, b.MinY),
            Math.Min(a.MinZ, b.MinZ),
            Math.Max(a.MaxX, b.MaxX),
            Math.Max(a.MaxY, b.MaxY),
            Math.Max(a.MaxZ, b.MaxZ));

    private static bool Intersects(
        in TerrainSampleBounds a,
        in TerrainSampleBounds b) =>
        a.MinX <= b.MaxX && a.MaxX >= b.MinX &&
        a.MinY <= b.MaxY && a.MaxY >= b.MinY &&
        a.MinZ <= b.MaxZ && a.MaxZ >= b.MinZ;

    /// <summary>
    /// Submits camera/source changes to a dedicated selector and applies completed
    /// results without waiting. The old full-world selection remains active while
    /// a replacement is being calculated.
    /// </summary>
    public bool UpdateSelection(
        TerrainWorldData world,
        in TerrainLodCamera camera,
        Func<TerrainSampleBounds, int>? maximumAllowedLod = null,
        bool coarseBootstrap = false)
    {
        ArgumentNullException.ThrowIfNull(world);

        bool selectionChanged = DrainSelectionResults(world.Version);
        PruneStaleCache(256);

        long sourceVersion = world.Version;
        if (sourceVersion != _meshGenerationSourceVersion)
        {
            _meshGenerationSourceVersion = sourceVersion;
            _workers.SetActiveGeneration(sourceVersion, _desiredSet);
        }

        bool sourceChanged = sourceVersion != _lastRequestedSourceVersion;
        bool maximumChanged = _maximumLod != _lastRequestedMaximumLod;
        bool projectionChanged =
            !_hasRequestedCamera ||
            camera.ViewportHeight != _lastRequestedCamera.ViewportHeight ||
            MathF.Abs(camera.VerticalFovRadians - _lastRequestedCamera.VerticalFovRadians) > 1e-4f ||
            MathF.Abs(camera.TargetErrorPixels - _lastRequestedCamera.TargetErrorPixels) > 1e-4f;
        bool cameraMoved = !_hasRequestedCamera || CameraMovedEnough(camera);
        bool bootstrapModeChanged = !_hasRequestedCamera ||
            coarseBootstrap != _lastRequestedCoarseBootstrap;
        bool intervalElapsed = _lastRequestTimestamp == 0 ||
            Stopwatch.GetElapsedTime(_lastRequestTimestamp).TotalMilliseconds >= 250d;

        bool hasPendingEdit = !_pendingEditBounds.IsEmpty;
        bool canSelectLocally =
            !coarseBootstrap &&
            hasPendingEdit &&
            _pendingEditCanPatch &&
            _selectedSourceVersion >= 0 &&
            _selectedMaximumLod == _maximumLod &&
            !maximumChanged &&
            !projectionChanged &&
            !cameraMoved;

        bool requestFull =
            bootstrapModeChanged ||
            maximumChanged ||
            projectionChanged ||
            !_hasRequestedCamera ||
            (intervalElapsed && sourceChanged && !canSelectLocally);
        // Brush edits are coalesced by the selector's one-item DropOldest
        // channel. Do not add the camera-selection 250 ms throttle to edit latency.
        bool requestLocal =
            canSelectLocally &&
            sourceChanged;
        bool requestCameraIncremental =
            !coarseBootstrap &&
            intervalElapsed &&
            cameraMoved &&
            !sourceChanged &&
            _selectedSourceVersion >= 0 &&
            _selectedMaximumLod == _maximumLod &&
            !maximumChanged &&
            !projectionChanged &&
            _pendingEditBounds.IsEmpty;

        if (requestFull || requestLocal || requestCameraIncremental)
        {
            TerrainLodSelectionSnapshot snapshot = world.CaptureLodSelectionSnapshot();
            long generation = _requestGeneration + 1;
            var request = new TerrainLodSelectionRequest(
                generation,
                _maximumLod,
                snapshot,
                camera,
                maximumAllowedLod,
                IsLocalUpdate: requestLocal,
                IsCameraIncremental: requestCameraIncremental,
                ChangedBounds: requestLocal ? _pendingEditBounds : default,
                IsCoarseBootstrap: coarseBootstrap);

            if (_selectionWorker.TryRequest(request))
            {
                _requestGeneration = generation;
                _lastRequestedCamera = camera;
                _lastRequestTimestamp = Stopwatch.GetTimestamp();
                _lastRequestedSourceVersion = sourceVersion;
                _lastRequestedMaximumLod = _maximumLod;
                _hasRequestedCamera = true;
                _lastRequestedCoarseBootstrap = coarseBootstrap;

                string kind = coarseBootstrap
                    ? "coarse-bootstrap"
                    : requestLocal
                    ? "local-edit"
                    : requestCameraIncremental ? "camera-incremental" : "full";
                TerrainDiagnostics.Meshing(
                    $"LOD_SELECTION_REQUEST generation={generation} version={sourceVersion} " +
                    $"kind={kind} " +
                    $"bounds={(requestLocal ? _pendingEditBounds.ToString() : "world")}");
            }
        }

        return selectionChanged;
    }

    /// <summary>
    /// Applies the GPU-produced leaf selection. The CPU only consumes the bounded
    /// selected-leaf list and orders missing source captures; it does not traverse
    /// or refine the octree.
    /// </summary>
    public bool ApplyGpuSelection(
        in TerrainGpuLodSelectionResult gpuResult,
        long currentSourceVersion)
    {
        if (gpuResult.SourceVersion != currentSourceVersion ||
            gpuResult.MaximumLod != _maximumLod ||
            gpuResult.Commands is null)
            return false;

        ulong signature = ComputeGpuSelectionSignature(gpuResult.Commands);
        var selection = new TerrainLodSelectionResult(
            gpuResult.Commands,
            gpuResult.Statistics,
            signature);

        bool changed = ApplySelection(
            gpuResult.SourceVersion,
            gpuResult.MaximumLod,
            selection,
            _pendingEditBounds,
            localSelection: false,
            isCoarseBootstrap: gpuResult.IsCoarseBootstrap);

        PrioritizeMissingCaptures(gpuResult.PriorityRequests);
        return changed;
    }

    private void PrioritizeMissingCaptures(
        ReadOnlySpan<TerrainLodDrawCommand> priorityRequests)
    {
        if (_captureCommands.Count == 0)
            return;

        _priorityCommandScratch.Clear();
        _priorityCommandSet.Clear();

        for (int i = 0; i < priorityRequests.Length; i++)
        {
            TerrainLodDrawCommand command = priorityRequests[i];
            if (_missingSet.Contains(command) &&
                _priorityCommandSet.Add(command))
                _priorityCommandScratch.Add(command);
        }

        for (int i = 0; i < _captureCommands.Count; i++)
        {
            TerrainLodDrawCommand command = _captureCommands[i];
            if (_missingSet.Contains(command) &&
                _priorityCommandSet.Add(command))
                _priorityCommandScratch.Add(command);
        }

        _captureCommands.Clear();
        _captureCommands.AddRange(_priorityCommandScratch);
        _nextCommand = 0;
    }

    private static ulong ComputeGpuSelectionSignature(
        ReadOnlySpan<TerrainLodDrawCommand> commands)
    {
        ulong xor = 0UL;
        ulong sum = 0UL;
        foreach (TerrainLodDrawCommand command in commands)
        {
            TerrainLodNodeKey node = command.Node;
            ulong hash = 14695981039346656037UL;
            Mix(ref hash, (uint)node.Lod);
            Mix(ref hash, unchecked((uint)node.X));
            Mix(ref hash, unchecked((uint)node.Y));
            Mix(ref hash, unchecked((uint)node.Z));
            Mix(ref hash, command.TransitionMask);
            xor ^= BitOperations.RotateLeft(hash, (int)(hash & 63UL));
            sum += hash * 0x9E3779B185EBCA87UL;
        }
        return xor ^ BitOperations.RotateLeft(sum, 23) ^ (ulong)commands.Length;

        static void Mix(ref ulong hash, uint value)
        {
            hash ^= value;
            hash *= 1099511628211UL;
        }
    }

    private int CacheSurfaceFreePackets(
        HashSet<TerrainLodNodeKey>? surfaceFreeNodes,
        long sourceVersion)
    {
        if (surfaceFreeNodes is null || surfaceFreeNodes.Count == 0)
            return 0;

        int cached = 0;
        foreach (TerrainLodDrawCommand command in _commands)
        {
            if (!surfaceFreeNodes.Contains(command.Node))
                continue;

            TerrainChunkCoord rendererKey = TerrainLodPacketAdapter.GetRendererKey(
                command.Node, command.TransitionMask);
            _packetCache[command] = new TerrainLodCachedGeometry(
                false, 0UL, rendererKey, 0, 0, sourceVersion);
            _missingSet.Remove(command);
            _retryAttempts.Remove(command);
            _previousPatchGeometry.Remove(command.Node);
            cached++;
        }

        _missingPackets = _missingSet.Count;
        return cached;
    }

    private void RebuildCaptureQueue()
    {
        _captureCommands.Clear();
        foreach (TerrainLodDrawCommand command in _commands)
        {
            if (_missingSet.Contains(command))
                _captureCommands.Add(command);
        }

        _nextCommand = 0;
    }

    private bool DrainSelectionResults(long currentSourceVersion)
    {
        bool changed = false;
        while (_selectionWorker.TryDequeue(out TerrainLodSelectionWorkResult result))
        {
            if (result.Generation <= _appliedGeneration ||
                result.Generation != _requestGeneration ||
                result.SourceVersion != currentSourceVersion ||
                result.MaximumLod != _maximumLod)
                continue;

            _appliedGeneration = result.Generation;
            if (result.Error is not null)
            {
                LastBuildError = result.Error;
                _lastRequestedSourceVersion = -1;
                TerrainDiagnostics.Meshing(
                    $"LOD_SELECTION_ERROR generation={result.Generation} " +
                    $"version={result.SourceVersion} maximumLod={result.MaximumLod} " +
                    $"local={result.IsLocalUpdate} message={result.Error.Message}");
                continue;
            }

            // The source version matched, so this bounds union contains every edit
            // represented by the immutable snapshot, including coalesced brush strokes.
            TerrainSampleBounds changedBounds = _pendingEditBounds;
            changed |= ApplySelection(
                result.SourceVersion,
                result.MaximumLod,
                result.Selection,
                changedBounds,
                result.IsLocalUpdate,
                result.IsCoarseBootstrap);
        }

        return changed;
    }

    private bool ApplySelection(
        long sourceVersion,
        int maximumLod,
        in TerrainLodSelectionResult result,
        in TerrainSampleBounds changedBounds,
        bool localSelection,
        bool isCoarseBootstrap)
    {
        bool topologySame =
            maximumLod == _selectedMaximumLod &&
            result.Chunks.Length == _desiredSet.Count &&
            result.Signature == _selectionSignature;

        Statistics = result.Statistics;
        if (topologySame &&
            sourceVersion == _selectedSourceVersion &&
            changedBounds.IsEmpty)
            return false;

        HashSet<TerrainLodDrawCommand> nextDesiredSet =
            result.CommandSet ?? new HashSet<TerrainLodDrawCommand>(result.Chunks);
        Dictionary<TerrainLodNodeKey, TerrainLodDrawCommand> nextNodeLookup =
            result.NodeLookup ??
            result.Chunks.ToDictionary(static command => command.Node);

        bool patchExistingCoverage = !changedBounds.IsEmpty;

        if (topologySame && patchExistingCoverage)
        {
            int affected = InvalidateLocalPackets(changedBounds, nextNodeLookup);

            _selectedSourceVersion = sourceVersion;
            _pendingEditBounds = TerrainSampleBounds.Empty;
            _pendingEditCanPatch = false;
            _activeGeometryAtEdit = null;
            int surfaceFreePackets = CacheSurfaceFreePackets(
                result.SurfaceFreeNodes, sourceVersion);
            RebuildCaptureQueue();
            _workers.SetActiveGeneration(sourceVersion, _desiredSet);
            _meshGenerationSourceVersion = sourceVersion;
            LastBuildError = null;

            TerrainDiagnostics.Meshing(
                $"LOD_SELECTION_APPLIED version={sourceVersion} nodes={_commands.Length} " +
                $"missing={_missingPackets} surfaceFree={surfaceFreePackets} " +
                $"bootstrap={isCoarseBootstrap} affectedPending={affected} " +
                $"localSelection={localSelection} patchCoverage=true topologySame=true " +
                $"evaluated={result.Statistics.EvaluatedNodes} " +
                $"featureSplits={result.Statistics.FeatureSplitNodes} " +
                $"projectionSplits={result.Statistics.ProjectionSplitNodes} " +
                $"topologySplits={result.Statistics.TopologySplitNodes} " +
                $"cameraCandidates={result.Statistics.CameraCandidateNodes} fastPatch=true");
            return true;
        }

        _affectedMissingCommands.Clear();

        // A full camera selection can also retire nodes that had a pending
        // unchanged-geometry comparison from an earlier brush revision.
        _stalePatchNodes.Clear();
        foreach (TerrainLodNodeKey node in _previousPatchGeometry.Keys)
            if (!nextNodeLookup.ContainsKey(node))
                _stalePatchNodes.Add(node);
        foreach (TerrainLodNodeKey node in _stalePatchNodes)
            _previousPatchGeometry.Remove(node);
        _stalePatchNodes.Clear();

        if (patchExistingCoverage)
        {
            foreach (TerrainLodDrawCommand previous in _desiredSet)
            {
                bool removed = !nextDesiredSet.Contains(previous);
                TerrainSampleBounds meshBounds = previous.Node.Bounds(_chunkCells)
                    .Expand(2 * previous.Node.Step);
                bool touched = Intersects(meshBounds, changedBounds);

                if (!removed && !touched)
                    continue;

                // Keep the old resident key as a fallback. The rebuilt packet is
                // compared by its physical geometry hash before a new GPU upload.
                if (!nextNodeLookup.ContainsKey(previous.Node))
                {
                    _previousPatchGeometry.Remove(previous.Node);
                }
                else if (_packetCache.TryGetValue(previous, out TerrainLodCachedGeometry oldGeometry))
                {
                    if (!oldGeometry.HasSurface ||
                        _activeGeometryAtEdit?.ContainsKey(oldGeometry.RendererKey) == true)
                    {
                        _previousPatchGeometry[previous.Node] = oldGeometry;
                    }
                    else
                    {
                        _previousPatchGeometry.Remove(previous.Node);
                    }
                }
                else if (_previousPatchGeometry.TryGetValue(
                             previous.Node, out TerrainLodCachedGeometry pendingGeometry) &&
                         pendingGeometry.HasSurface &&
                         _activeGeometryAtEdit?.ContainsKey(pendingGeometry.RendererKey) != true)
                {
                    _previousPatchGeometry.Remove(previous.Node);
                }

                _packetCache.Remove(previous);
                _retryAttempts.Remove(previous);
                _missingSet.Remove(previous);
            }

            _commands = result.Chunks;
            _desiredSet = nextDesiredSet;

            _missingSet.RemoveWhere(command => !_desiredSet.Contains(command));
            int firstMissingIndex = _commands.Length;
            for (int i = 0; i < _commands.Length; i++)
            {
                TerrainLodDrawCommand command = _commands[i];
                if (_packetCache.ContainsKey(command))
                {
                    _missingSet.Remove(command);
                    continue;
                }

                _missingSet.Add(command);
                if (firstMissingIndex == _commands.Length)
                    firstMissingIndex = i;

                if (IsLocalMeshAffected(command.Node, changedBounds))
                    _affectedMissingCommands.Add(command);
            }

            _missingPackets = _missingSet.Count;
            _nextCommand = firstMissingIndex;
        }
        else
        {
            if (_commands.Length > 0)
                _pendingCachePrune.Enqueue(_commands);

            _commands = result.Chunks;
            _desiredSet = nextDesiredSet;
            _nextCommand = 0;

            _retryAttempts.Clear();
            _missingSet.Clear();
            foreach (TerrainLodDrawCommand command in _commands)
                if (!_packetCache.ContainsKey(command))
                    _missingSet.Add(command);

            _missingPackets = _missingSet.Count;
        }

        _selectionRevision++;
        _packetGeneration++;
        _selectedSourceVersion = sourceVersion;
        _selectedMaximumLod = maximumLod;
        _selectionSignature = result.Signature;
        LastBuildError = null;

        _urgentEditQueue.Clear();
        _urgentEditSet.Clear();
        _retryQueue.Clear();
        _retrySet.Clear();

        if (patchExistingCoverage)
        {
            // Only nodes intersecting the edited volume are urgent. The normal
            // command cursor continues filling the rest of the world in the background.
            foreach (TerrainLodDrawCommand command in _affectedMissingCommands)
                QueueUrgentEdit(command);
        }

        _pendingEditBounds = TerrainSampleBounds.Empty;
        _pendingEditCanPatch = false;
        _activeGeometryAtEdit = null;

        int cachedSurfaceFree = CacheSurfaceFreePackets(
            result.SurfaceFreeNodes, sourceVersion);
        RebuildCaptureQueue();
        _workers.SetActiveGeneration(sourceVersion, _desiredSet);
        _meshGenerationSourceVersion = sourceVersion;
        TerrainDiagnostics.Meshing(
            $"LOD_SELECTION_APPLIED version={sourceVersion} nodes={_commands.Length} " +
            $"missing={_missingPackets} surfaceFree={cachedSurfaceFree} " +
            $"bootstrap={isCoarseBootstrap} affectedPending={_urgentEditQueue.Count} " +
            $"localSelection={localSelection} patchCoverage={patchExistingCoverage} " +
            $"topologySame={topologySame} " +
            $"evaluated={result.Statistics.EvaluatedNodes} " +
            $"featureSplits={result.Statistics.FeatureSplitNodes} " +
            $"projectionSplits={result.Statistics.ProjectionSplitNodes} " +
            $"topologySplits={result.Statistics.TopologySplitNodes} " +
            $"cameraCandidates={result.Statistics.CameraCandidateNodes}");
        return true;
    }

    private int InvalidateLocalPackets(
        in TerrainSampleBounds changedBounds,
        IReadOnlyDictionary<TerrainLodNodeKey, TerrainLodDrawCommand> nodeLookup)
    {
        int scheduled = 0;

        // Mesh samples and Transvoxel transition sheets read a small halo around
        // the node. Enumerate candidate node coordinates directly instead of
        // scanning all ~80k desired leaves for every brush stroke.
        for (int lod = 0; lod <= _maximumLod; lod++)
        {
            int step = 1 << lod;
            int size = _chunkCells << lod;
            int padding = step * 2;

            int minX = Math.Max(0, (changedBounds.MinX - padding) / size);
            int minY = Math.Max(0, (changedBounds.MinY - padding) / size);
            int minZ = Math.Max(0, (changedBounds.MinZ - padding) / size);
            int maxX = (int)Math.Max(0L, ((long)changedBounds.MaxX + padding) / size);
            int maxY = (int)Math.Max(0L, ((long)changedBounds.MaxY + padding) / size);
            int maxZ = (int)Math.Max(0L, ((long)changedBounds.MaxZ + padding) / size);

            for (int z = minZ; z <= maxZ; z++)
            for (int y = minY; y <= maxY; y++)
            for (int x = minX; x <= maxX; x++)
            {
                var node = new TerrainLodNodeKey(lod, x, y, z);
                if (!nodeLookup.TryGetValue(node, out TerrainLodDrawCommand command))
                    continue;

                if (_packetCache.Remove(command, out TerrainLodCachedGeometry oldGeometry))
                {
                    if (!oldGeometry.HasSurface ||
                        _activeGeometryAtEdit?.ContainsKey(oldGeometry.RendererKey) == true)
                    {
                        _previousPatchGeometry[node] = oldGeometry;
                    }
                    else
                    {
                        _previousPatchGeometry.Remove(node);
                    }
                }
                else if (_previousPatchGeometry.TryGetValue(
                             node, out TerrainLodCachedGeometry pendingGeometry) &&
                         pendingGeometry.HasSurface &&
                         _activeGeometryAtEdit?.ContainsKey(pendingGeometry.RendererKey) != true)
                {
                    _previousPatchGeometry.Remove(node);
                }

                _retryAttempts.Remove(command);
                if (_missingSet.Add(command))
                    _missingPackets++;

                if (QueueUrgentEdit(command))
                    scheduled++;
            }
        }

        return scheduled;
    }

    private bool IsLocalMeshAffected(
        in TerrainLodNodeKey node,
        in TerrainSampleBounds changedBounds)
    {
        TerrainSampleBounds meshBounds = node.Bounds(_chunkCells).Expand(2 * node.Step);
        return Intersects(meshBounds, changedBounds);
    }

    private bool QueueUrgentEdit(in TerrainLodDrawCommand command)
    {
        if (!_urgentEditSet.Add(command))
            return false;

        _urgentEditQueue.Enqueue(command);
        return true;
    }

    private void PruneStaleCache(int maxCommands)
    {
        int processed = 0;
        while (processed < maxCommands && _pendingCachePrune.TryPeek(out TerrainLodDrawCommand[] commands))
        {
            if (_pendingCachePruneIndex >= commands.Length)
            {
                _pendingCachePrune.Dequeue();
                _pendingCachePruneIndex = 0;
                continue;
            }

            TerrainLodDrawCommand command = commands[_pendingCachePruneIndex++];
            if (!_desiredSet.Contains(command))
            {
                _packetCache.Remove(command);
                _retryAttempts.Remove(command);
                if (_missingSet.Remove(command))
                    _missingPackets--;
            }

            processed++;
        }
    }

    private bool CameraMovedEnough(in TerrainLodCamera camera)
    {
        const float PositionThresholdMeters = 1f;
        return Vector3.DistanceSquared(camera.Position, _lastRequestedCamera.Position) >=
               PositionThresholdMeters * PositionThresholdMeters;
    }

    /// <summary>
    /// Captures and submits at most maxNodes immutable mesh snapshots this frame.
    /// The source revision must match the latest completed asynchronous selection.
    /// </summary>
    public int EnqueueSnapshotBatch(
        TerrainWorldData world,
        int maxNodes = 16,
        double captureBudgetMs = 2.0d)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (maxNodes <= 0 || captureBudgetMs <= 0d ||
            world.Version != _selectedSourceVersion ||
            _selectedMaximumLod != _maximumLod)
            return 0;

        long started = Stopwatch.GetTimestamp();
        int queued = 0;
        int processed = 0;
        TerrainLodSelectionSnapshot sourceSnapshot = _meshSourceSnapshot is
            TerrainLodSelectionSnapshot cached &&
            cached.Version == world.Version
                ? cached
                : (_meshSourceSnapshot = world.CaptureLodSelectionSnapshot());

        while (processed < maxNodes &&
               (processed == 0 || Stopwatch.GetElapsedTime(started).TotalMilliseconds < captureBudgetMs))
        {
            bool isUrgent = _urgentEditQueue.TryPeek(out TerrainLodDrawCommand urgentCommand);
            TerrainLodDrawCommand retryCommand = default;
            bool isRetry = !isUrgent &&
                _retryQueue.TryPeek(out retryCommand);
            if (!isUrgent && !isRetry && _nextCommand >= _captureCommands.Count)
                break;

            TerrainLodDrawCommand command = isUrgent
                ? urgentCommand
                : isRetry
                    ? retryCommand
                    : _captureCommands[_nextCommand];

            var inFlightKey = (world.Version, command);
            if (_inFlight.Contains(inFlightKey))
            {
                if (isUrgent)
                {
                    _urgentEditQueue.Dequeue();
                    _urgentEditSet.Remove(command);
                }
                else if (isRetry)
                {
                    _retryQueue.Dequeue();
                    _retrySet.Remove(command);
                }
                else
                    _nextCommand++;

                processed++;
                continue;
            }

            if (_packetCache.ContainsKey(command))
            {
                if (_missingSet.Remove(command) && _missingPackets > 0)
                    _missingPackets--;

                if (isUrgent)
                {
                    _urgentEditQueue.Dequeue();
                    _urgentEditSet.Remove(command);
                }
                else if (isRetry)
                {
                    _retryQueue.Dequeue();
                    _retrySet.Remove(command);
                }
                else
                    _nextCommand++;

                processed++;
                continue;
            }

            if (!_workers.CanAccept)
                break;

            // GPU mesh jobs never use the CPU bake store. Keep their source
            // fingerprint cheap and submit only the immutable revision + node key;
            // the bounded worker queue captures the tile view and edited-page halo.
            bool useBake = !TerrainGpuSourceSampleBlock.MeshEnabled;
            ulong sourceFingerprint = useBake
                ? world.GetLodBakeSourceFingerprint(command.Node, _chunkCells)
                : 0UL;
            TerrainTileSnapshot? snapshot = null;
            if (useBake && _workers.HasBake(command, sourceFingerprint))
                snapshot = null;

            if (!_workers.TryEnqueue(
                    _selectionRevision,
                    world.Version,
                    command,
                    snapshot,
                    sourceSnapshot,
                    sourceFingerprint))
                break;
            _inFlight.Add(inFlightKey);

            if (isUrgent)
            {
                _urgentEditQueue.Dequeue();
                _urgentEditSet.Remove(command);
            }
            else if (isRetry)
            {
                _retryQueue.Dequeue();
                _retrySet.Remove(command);
            }
            else
                _nextCommand++;

            queued++;
            processed++;
        }

        return queued;
    }

    public int DrainCompleted(
        TerrainWorldData world,
        Action<TerrainLodMeshPacket, TerrainChunkCoord> accept,
        int maxResults = 32)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(accept);
        if (maxResults <= 0)
            return 0;

        int accepted = 0;
        int drained = 0;
        while (drained < maxResults && _workers.TryDequeue(out TerrainLodBuildResult result))
        {
            drained++;
            TerrainGpuSourceSampleBlock? gpuSamples = result.Packet?.GpuSourceSamples;
            bool gpuSamplesTransferred = false;
            try
            {
                _inFlight.Remove((result.SourceVersion, result.Command));
            if (result.SourceVersion != world.Version ||
                result.SourceVersion != _selectedSourceVersion ||
                _selectedMaximumLod != _maximumLod ||
                !_desiredSet.Contains(result.Command))
                continue;

            // A worker may have captured GPU-only data just before a runtime
            // failure disabled the backend. Discard that packet and recapture
            // this command through CPU Transvoxel.
            if (!TerrainGpuSourceSampleBlock.MeshEnabled && gpuSamples is not null)
            {
                _packetCache.Remove(result.Command);
                if (_missingSet.Add(result.Command))
                    _missingPackets++;
                RebuildCaptureQueue();
                TerrainDiagnostics.Meshing(
                    $"LOD_GPU_PACKET_REJECTED node={result.Command.Node} " +
                    $"mask={result.Command.TransitionMask} fallback=cpu-transvoxel");
                continue;
            }

            // A late worker completion must not replace a same-version
            // surface-free classification with a redundant mesh packet.
            if (_packetCache.TryGetValue(
                    result.Command, out TerrainLodCachedGeometry cachedGeometry) &&
                !cachedGeometry.HasSurface &&
                cachedGeometry.SourceVersion == result.SourceVersion)
                continue;

            if (result.Skipped || result.NeedsSnapshot)
            {
                if (_retrySet.Add(result.Command))
                    _retryQueue.Enqueue(result.Command);
                continue;
            }

            if (result.Error is not null)
            {
                LastBuildError = result.Error;
                _retryAttempts.TryGetValue(result.Command, out int attempts);
                if (attempts < 1 && _retrySet.Add(result.Command))
                {
                    _retryAttempts[result.Command] = attempts + 1;
                    _retryQueue.Enqueue(result.Command);
                }
                continue;
            }

            _retryAttempts.Remove(result.Command);
            if (_missingSet.Remove(result.Command) && _missingPackets > 0)
                _missingPackets--;

            bool hasPreviousGeometry = _previousPatchGeometry.Remove(
                result.Command.Node, out TerrainLodCachedGeometry previousGeometry);
            if (hasPreviousGeometry)
            {
                bool sameEmptyGeometry =
                    !previousGeometry.HasSurface && result.Packet is null;
                bool sameSurfaceGeometry =
                    previousGeometry.HasSurface &&
                    result.Packet is TerrainLodMeshPacket rebuiltPacket &&
                    previousGeometry.GeometryHash == rebuiltPacket.GeometryHash;

                if (sameEmptyGeometry || sameSurfaceGeometry)
                {
                    // Reuse the exact old renderer key. The Vulkan cache still owns
                    // the matching VMA buffers, so no replacement upload is needed.
                    _packetCache[result.Command] = previousGeometry with
                    {
                        SourceVersion = result.SourceVersion
                    };
                    LastBuildError = null;
                    continue;
                }
            }

            if (result.Packet is not TerrainLodMeshPacket packet)
            {
                _packetCache[result.Command] = new TerrainLodCachedGeometry(
                    false, 0UL, default, 0, 0, result.SourceVersion);
                continue;
            }

            TerrainChunkCoord rendererKey = hasPreviousGeometry && previousGeometry.HasSurface
                ? previousGeometry.RendererKey
                : TerrainLodPacketAdapter.GetRendererKey(packet, PacketGeneration);
            _packetCache[result.Command] = new TerrainLodCachedGeometry(
                true,
                packet.GeometryHash,
                rendererKey,
                packet.Positions.Length,
                packet.TriangleCount,
                packet.SourceVersion);
            LastBuildError = null;
            accept(packet, rendererKey);
            gpuSamplesTransferred = true;
            accepted++;
            }
            finally
            {
                if (!gpuSamplesTransferred)
                    gpuSamples?.Dispose();
            }
        }

        return accepted;
    }

    public bool IsBoundsReadyAtSourceVersion(
        in TerrainSampleBounds bounds,
        long sourceVersion)
    {
        if (bounds.IsEmpty || _commands.Length == 0)
            return true;

        foreach (TerrainLodDrawCommand command in _commands)
        {
            TerrainSampleBounds meshBounds = command.Node.Bounds(_chunkCells)
                .Expand(2 * command.Node.Step);
            if (!Intersects(meshBounds, bounds))
                continue;

            if (!_packetCache.TryGetValue(command, out TerrainLodCachedGeometry geometry) ||
                geometry.SourceVersion < sourceVersion)
                return false;
        }

        return true;
    }

    public bool TryGetCachedGeometry(
        TerrainLodDrawCommand command,
        out TerrainLodCachedGeometry geometry) =>
        _packetCache.TryGetValue(command, out geometry);

    public async ValueTask DisposeAsync()
    {
        await _selectionWorker.DisposeAsync().ConfigureAwait(false);
        await _workers.DisposeAsync().ConfigureAwait(false);

        while (_workers.TryDequeue(out TerrainLodBuildResult pending))
            pending.Packet?.GpuSourceSamples?.Dispose();
    }
}
