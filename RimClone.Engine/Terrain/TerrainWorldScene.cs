using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;

using RimClone.Engine.Diagnostics;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainWorldScene : IDisposable, IAsyncDisposable
{
    // Each small batch can publish finished tiles while subsequent batches are pending.
    private const int MaxConcurrentTileBuilds = 7;
    // Keep the producer rate aligned with TerrainGpuRegularMesher's
    // MaximumProceduralSdfJobsPerFrame. Each accepted packet allocates a GPU
    // source block immediately; publishing 24 while dispatching only 8 lets
    // the pending GPU-source queue grow without bound and exhaust device memory.
    private const int MaxLodGpuUploadsPerFrame = 8;
    private const int MaxTilesPerBuildBatch = 128;
    private const int MaxPublishedTilesPerFrame = 128;
    private const int MaxSnapshotsPerFrame = 512;
    private const double SnapshotCaptureBudgetMs = 4.0d;
    private const int ViewRadiusQuantizationTiles = 4;
    private const int VerticalSelectionCacheCapacity = 65_536;

    private readonly TerrainWorldData _world;
    private readonly TerrainLodBuildCoordinator _lodCoordinator;
    private readonly TerrainSourceHierarchy.SharedNodeCache _adaptiveHierarchyCache = new(262_144);
    private readonly TerrainGpuLodHierarchyWorker _gpuLodHierarchyWorker = new();
    private TerrainGpuLodHierarchyData? _latestGpuLodHierarchy;
    private bool _gpuLodHierarchyDirty;
    private long _requestedGpuLodSourceVersion = -1;
    private int _requestedGpuLodMaximum = -1;
    private int _gpuLodHierarchyFailures;
    private long _gpuLodHierarchyRetryTimestamp;
    private long _gpuLodSelectionRuns;
    private bool _gpuLodSelectionEnabled;
    private Dictionary<TerrainChunkCoord, ulong> _lodActiveHashes = new();
    private readonly Dictionary<TerrainChunkCoord, (int Vertices, int Triangles)> _lodActiveGeometryStats = new();
    private readonly HashSet<TerrainChunkCoord> _lodStagedKeys = new();
    private readonly Dictionary<TerrainLodRootKey, List<TerrainLodDrawCommand>> _lodCommandsByRoot = new();
    private readonly List<List<TerrainLodDrawCommand>> _lodCommandListPool = new(512);
    private readonly Dictionary<TerrainLodRootKey, TerrainLodRootKey> _lodPublicationParents = new();
    private readonly Dictionary<TerrainLodRootKey, byte> _lodPublicationRanks = new();
    private bool _rootGroupCheckpointWritten;
    private readonly Dictionary<TerrainLodRootKey, int> _lodPublicationGroupIndices = new();
    private readonly List<List<TerrainLodRootKey>> _lodPublicationGroups = new();
    private readonly List<List<TerrainLodRootKey>> _lodPublicationGroupPool = new(512);
    private readonly Dictionary<TerrainLodRootKey, List<TerrainChunkCoord>> _activeLodKeysByRoot = new();
    private readonly Dictionary<TerrainLodRootKey, (long Revision, int PacketGeneration)> _lodAppliedRootTokens = new();
    private readonly List<TerrainChunkCoord> _rootActiveKeys = new();
    private readonly HashSet<TerrainChunkCoord> _rootDesiredKeys = new();
    private long _lodGroupedRevision = long.MinValue;
    private int _lastMaximumLod = 3;
    private bool _lodBootstrapCompleted;
    private TerrainSampleBounds _pendingLodRootInvalidationBounds = TerrainSampleBounds.Empty;
    private readonly List<TerrainSampleBounds> _pendingAtomicPublicationBounds = new(8);
    private long _atomicPublicationGroupingRevision = long.MinValue;
    private readonly HashSet<TerrainChunkCoord> _lodValidKeys = new();
    private TerrainChunkCoord[] _activeLodChunks = [];
    private long _lodActiveVertices;
    private long _lodActiveTriangles;
    private long _appliedLodRevision = -1;
    private int _appliedPacketGeneration = -1;
    private long _lodValidityRevision = long.MinValue;
    private readonly Dictionary<TerrainChunkCoord, TerrainSurfacePacket> _detailPackets = new();
    private readonly HashSet<TerrainChunkCoord> _knownDetailTiles = new();
    private readonly HashSet<TerrainChunkCoord> _dirtyDetailTiles = new();
    private readonly Dictionary<TerrainChunkCoord, long> _tileGenerations = new();
    private readonly Dictionary<TerrainChunkColumnCoord, TerrainVerticalTileSelection> _verticalSelectionCache = new();
    private readonly Queue<TerrainChunkColumnCoord> _verticalSelectionCacheOrder = new();
    private readonly List<TerrainEditMarker> _recentEditMarkers = new(12);
    private TerrainSurfacePacket? _editMarkerPacket;
    private long _editMarkerRevision;

    private TerrainChunkCoord[] _detailCoordinates = [];
    private HashSet<TerrainChunkCoord> _desiredDetailTiles = [];
    private TerrainCaptureBatch? _pendingCaptureBatch;
    private Task? _pendingDetailBuild;
    private readonly ConcurrentQueue<TerrainTileBuildResult> _completedDetailTiles = new();
    private int _nextDetailCoordinateIndex;
    private int _detailCenterTileX = int.MinValue;
    private int _detailCenterTileZ = int.MinValue;
    private int _detailRadiusTiles = int.MinValue;
    private long _nextTileGeneration;

    private readonly LinkedList<TerrainPendingBrushEdit> _pendingBrushEdits = new();
    private readonly List<TerrainFastLodEdit> _fastLodEdits = new(64);
    private readonly List<long> _fastLodRetireIds = new(16);
    private TerrainFastLodEdit[] _fastLodEditsSnapshot = [];
    private Task<TerrainBrushEditBuildResult>? _pendingBrushBuild;
    private TerrainPendingBrushEdit _activeBrushEdit;
    private long _nextFastLodEditId;
    private long _fastLodEditRevision;

    public TerrainStorageStatistics StorageStatistics => _world.GetStorageStatistics();
    public TerrainBaseDensityCacheStatistics BaseDensityCacheStatistics => _world.BaseDensityCacheStatistics;
    internal TerrainWorldData WorldForRaycast => _world;
    public bool UseDetailedSurface => true;
    public bool IsBuildingDetail =>
        !_lodCoordinator.IsReady ||
        _pendingCaptureBatch is not null ||
        _pendingDetailBuild is not null ||
        !_completedDetailTiles.IsEmpty ||
        _nextDetailCoordinateIndex < _detailCoordinates.Length ||
        _dirtyDetailTiles.Count > 0;
    public TerrainChunkCoord[] ActiveLodChunks => _activeLodChunks;
    public TerrainLodSelectionStatistics LodStatistics => _lodCoordinator.Statistics;
    public int LodMissingPacketCount => _lodCoordinator.MissingPacketCount;
    public int LodPendingCaptureCount => LodMissingPacketCount;
    public int LodRegularCaptureBacklogCount => _lodCoordinator.RegularCaptureBacklogCount;
    public int LodUrgentCaptureBacklogCount => _lodCoordinator.UrgentCaptureBacklogCount;
    public int LodRetryCaptureBacklogCount => _lodCoordinator.RetryCaptureBacklogCount;
    public int LodQueuedRequestCount => _lodCoordinator.QueuedRequestCount;
    public int LodInFlightCount => _lodCoordinator.InFlightCount;
    public int LodDesiredChunkCount => _lodCoordinator.DesiredChunkCount;
    public int LodWorkerCount => _lodCoordinator.WorkerCount;
    public long WorldSourceVersion => _world.Version;

    public long LodSelectionWorkerRuns => _gpuLodSelectionEnabled
        ? _gpuLodSelectionRuns
        : _lodCoordinator.SelectionWorkerRuns;
    public double LodSelectionMilliseconds => _gpuLodSelectionEnabled
        ? 0d
        : _lodCoordinator.LastSelectionMilliseconds;
    public bool GpuLodBootstrap => !_lodBootstrapCompleted;
    public string? LodBuildError => _lodCoordinator.LastBuildErrorMessage;
    public bool IsCapturingDetail => _pendingCaptureBatch is not null;
    public bool IsBuildingOverview => false;
    public bool CanEdit => true;
    public int FastLodEditCount => _fastLodEdits.Count;
    public bool IsSynchronizingEdits =>
        _pendingBrushBuild is not null || _pendingBrushEdits.Count > 0 || _fastLodEdits.Count > 0;
    public long FastLodEditRevision => _fastLodEditRevision;
    public TerrainFastLodEdit[] FastLodEdits => _fastLodEditsSnapshot;
    public long EditMarkerRevision => _editMarkerRevision;
    public TerrainSurfacePacket? EditMarkerPacket
    {
        get
        {
            if (_recentEditMarkers.Count == 0)
                return null;

            if (_editMarkerPacket is null ||
                _editMarkerPacket.SourceVersion != _editMarkerRevision)
            {
                _editMarkerPacket = TerrainEditMarkerBuilder.Build(
                    _world.OriginMeters,
                    _recentEditMarkers.ToArray(),
                    _editMarkerRevision);
            }

            return _editMarkerPacket;
        }
    }
    public int RecentEditMarkerCount => _recentEditMarkers.Count;
    public float ActiveMeshStepMeters => TerrainGrid.SampleSpacingMeters;

    public Vector4 DetailBounds
    {
        get
        {
            float width = _world.WidthCells * TerrainGrid.SampleSpacingMeters;
            float depth = _world.DepthCells * TerrainGrid.SampleSpacingMeters;
            return new Vector4(
                _world.OriginMeters.X,
                _world.OriginMeters.Z,
                _world.OriginMeters.X + width,
                _world.OriginMeters.Z + depth);
        }
    }

    public Vector2 DetailYBounds => new(
        _world.OriginMeters.Y,
        _world.OriginMeters.Y + _world.HeightCells * TerrainGrid.SampleSpacingMeters);

    public bool ContainsDetailPosition(Vector3 position)
    {
        Vector4 bounds = DetailBounds;
        Vector2 verticalBounds = DetailYBounds;
        return position.X >= bounds.X && position.X <= bounds.Z &&
            position.Z >= bounds.Y && position.Z <= bounds.W &&
            position.Y >= verticalBounds.X && position.Y <= verticalBounds.Y;
    }

    public TerrainMeshStatistics MeshStatistics
    {
        get
        {
            long vertices = 0;
            long triangles = 0;
            long cpuBytes = 0;

            if (_activeLodChunks.Length > 0)
            {
                vertices = _lodActiveVertices;
                triangles = _lodActiveTriangles;
                // Active LOD geometry is no longer retained as full CPU packets.
                // Only compact key/hash metadata remains in the scene.
                cpuBytes = _lodActiveHashes.Count * (sizeof(int) * 3L + sizeof(ulong));
            }
            else
            {
                foreach (TerrainSurfacePacket packet in _detailPackets.Values)
                {
                    vertices += packet.Positions.Length;
                    triangles += packet.TriangleCount;
                    cpuBytes += TerrainSurfaceCache.GetPacketBytes(packet);
                }
            }

            return new TerrainMeshStatistics(
                _activeLodChunks.Length > 0 ? _activeLodChunks.Length : _knownDetailTiles.Count,
                _activeLodChunks.Length > 0 ? _activeLodChunks.Length : _detailPackets.Count,
                vertices,
                triangles,
                cpuBytes);
        }
    }

    public long SurfaceTriangleCount => MeshStatistics.Triangles;
    public long SurfaceVertexCount => MeshStatistics.Vertices;

    public TerrainWorldScene(int lodWorkerCount = 4)
    {
        _world = TerrainWorldData.CreateDefault();
        _lodCoordinator = new TerrainLodBuildCoordinator(
            chunkCells: 32,
            maximumLod: 3,
            workerCount: Math.Clamp(lodWorkerCount, 1, 16),
            queueCapacity: 96,
            worldBakeFingerprint: _world.GetLodBakeWorldFingerprint());
    }

    public async ValueTask DisposeAsync()
    {
        if (_pendingBrushBuild is not null)
        {
            try { await _pendingBrushBuild.ConfigureAwait(false); }
            catch { /* Pending edit errors are reported during normal frame processing. */ }
        }

        await _gpuLodHierarchyWorker.DisposeAsync().ConfigureAwait(false);
        await _lodCoordinator.DisposeAsync().ConfigureAwait(false);
    }

    public void Dispose() =>
        DisposeAsync().AsTask().GetAwaiter().GetResult();

    // Initial coverage is emitted asynchronously as one maximum-LOD mesh per root.
    // The camera-selected Transvoxel surface replaces it after the full cover is active.
    public TerrainSurfacePacket[] BuildInitial() => [];

    /// <summary>
    /// Builds camera-selected LOD coverage asynchronously. Complete root volumes
    /// are published independently, while unfinished roots retain their prior cover.
    /// </summary>
    private void PumpGpuLodHierarchy(int maximumLod, bool enabled)
    {
        if (!enabled)
            return;

        while (_gpuLodHierarchyWorker.TryDequeue(
                   out TerrainGpuLodHierarchyBuildResult result))
        {
            if (result.SourceVersion != _world.Version ||
                result.MaximumLod != maximumLod)
                continue;

            if (result.Error is not null || result.Data is null)
            {
                _requestedGpuLodSourceVersion = -1;
                _requestedGpuLodMaximum = -1;
                _gpuLodHierarchyFailures = Math.Min(_gpuLodHierarchyFailures + 1, 6);
                int retryMilliseconds = Math.Min(
                    5_000,
                    100 << (_gpuLodHierarchyFailures - 1));
                _gpuLodHierarchyRetryTimestamp = Stopwatch.GetTimestamp() +
                    Stopwatch.Frequency * retryMilliseconds / 1_000;
                TerrainDiagnostics.Meshing(
                    $"GPU_LOD_HIERARCHY_ERROR version={result.SourceVersion} " +
                    $"maximumLod={result.MaximumLod} retryMs={retryMilliseconds} " +
                    $"error={result.Error?.GetType().Name}:{result.Error?.Message}");
                continue;
            }

            TerrainGpuLodHierarchyData data = result.Data!;
            _latestGpuLodHierarchy = data;
            _gpuLodHierarchyDirty = true;
            _gpuLodHierarchyFailures = 0;
            _gpuLodHierarchyRetryTimestamp = 0;
            TerrainDiagnostics.Meshing(
                $"GPU_LOD_HIERARCHY_READY version={data.SourceVersion} " +
                $"nodes={data.Nodes.Length} roots={data.RootCount} maximumLod={data.MaximumLod}");
        }

        bool hierarchyMatches =
            _latestGpuLodHierarchy is TerrainGpuLodHierarchyData current &&
            current.SourceVersion == _world.Version &&
            current.MaximumLod == maximumLod;
        if (hierarchyMatches ||
            (_requestedGpuLodSourceVersion == _world.Version &&
             _requestedGpuLodMaximum == maximumLod))
            return;

        if (_gpuLodHierarchyRetryTimestamp != 0 &&
            Stopwatch.GetTimestamp() < _gpuLodHierarchyRetryTimestamp)
            return;

        TerrainLodSelectionSnapshot snapshot = _world.CaptureLodSelectionSnapshot();
        if (!_gpuLodHierarchyWorker.TryRequest(
                snapshot,
                _adaptiveHierarchyCache,
                chunkCells: 32,
                maximumLod))
            return;

        _requestedGpuLodSourceVersion = _world.Version;
        _requestedGpuLodMaximum = maximumLod;
        TerrainDiagnostics.Meshing(
            $"GPU_LOD_HIERARCHY_REQUEST version={_world.Version} " +
            $"maximumLod={maximumLod} storedBlocks={_world.StoredBlockCount}");
    }

    public bool TryTakeGpuLodHierarchy(out TerrainGpuLodHierarchyData data)
    {
        if (_gpuLodHierarchyDirty &&
            _latestGpuLodHierarchy is TerrainGpuLodHierarchyData current &&
            current.SourceVersion == _world.Version &&
            current.MaximumLod == _lastMaximumLod)
        {
            _gpuLodHierarchyDirty = false;
            data = current;
            return true;
        }

        data = null!;
        return false;
    }

    public bool ApplyGpuLodSelection(in TerrainGpuLodSelectionResult result)
    {
        bool changed = _lodCoordinator.ApplyGpuSelection(result, _world.Version);
        if (result.SourceVersion == _world.Version &&
            result.MaximumLod == _lastMaximumLod)
        {
            _gpuLodSelectionRuns++;
            _gpuLodSelectionEnabled = true;
        }
        return changed;
    }

    public bool RequestCpuTerrainFallback(
        TerrainLodNodeKey node,
        byte transitionMask)
    {
        if (!_lodCoordinator.RequestCpuRebuild(node, transitionMask))
            return false;

        // Re-open publication for this root (and any connected transition roots).
        // The active draw list remains intact until the CPU replacement is ready.
        InvalidateRootCoverageForBounds(node.Bounds(32));
        return true;
    }

    public TerrainSurfaceChangeSet UpdateCameraLod(
        Vector3 cameraTarget,
        float cameraYaw,
        float cameraPitch,
        float cameraDistance,
        int viewportHeight,
        float targetErrorPixels,
        int maximumLod,
        int maxNodesPerFrame,
        double captureBudgetMs,
        bool useGpuLodSelection = true)
    {
        ProcessPendingBrushEdits();
        _lodCoordinator.SetMaximumLod(maximumLod);
        _gpuLodSelectionEnabled = useGpuLodSelection;
        PumpGpuLodHierarchy(maximumLod, useGpuLodSelection);
        _lastMaximumLod = maximumLod;

        if (!_lodBootstrapCompleted &&
            (_appliedLodRevision >= 0 || _lodCoordinator.IsReady))
        {
            _lodBootstrapCompleted = true;
            TerrainDiagnostics.Meshing(
                $"LOD_BOOTSTRAP_HANDOFF sourceVersion={_lodCoordinator.SelectedSourceVersion} " +
                $"ready={_lodCoordinator.IsReady} desired={_lodCoordinator.DesiredChunkCount}");
        }

        bool bootstrap = !_lodBootstrapCompleted;
        float selectionErrorPixels = bootstrap ? 1_000_000f : targetErrorPixels;
        Vector3 cameraPosition = GetCameraPosition(
            cameraTarget, cameraYaw, cameraPitch, cameraDistance);
        var lodCamera = new TerrainLodCamera(
            cameraPosition,
            Math.Max(1, viewportHeight),
            2f * MathF.Atan(1f / 2.25f),
            selectionErrorPixels);

        if (!useGpuLodSelection)
            _lodCoordinator.UpdateSelection(_world, lodCamera, coarseBootstrap: bootstrap);

        // Do not invalidate root tokens at stroke time: before the background
        // selector applies the new source version, a frame could mark old cached
        // geometry ready again. Invalidate only after the coordinator accepted
        // the matching source snapshot and invalidated affected packet-cache entries.
        bool editSourceApplied =
            !_pendingLodRootInvalidationBounds.IsEmpty &&
            _lodCoordinator.SelectedSourceVersion == _world.Version;
        if (editSourceApplied)
        {
            InvalidateRootCoverageForBounds(_pendingLodRootInvalidationBounds);
            _pendingLodRootInvalidationBounds = TerrainSampleBounds.Empty;
        }

        long revision = _lodCoordinator.SelectionRevision;
        int packetGeneration = _lodCoordinator.PacketGeneration;
        var removed = new List<TerrainChunkCoord>();

        if (_lodValidityRevision != revision)
        {
            _lodValidityRevision = revision;
            _lodValidKeys.Clear();
            foreach (TerrainChunkCoord activeKey in _activeLodChunks)
                _lodValidKeys.Add(activeKey);

            foreach (TerrainLodDrawCommand command in _lodCoordinator.Commands)
                if (_lodCoordinator.TryGetCachedGeometry(
                        command, out TerrainLodCachedGeometry cached) &&
                    cached.HasSurface)
                    _lodValidKeys.Add(cached.RendererKey);

            foreach (TerrainChunkCoord stagedKey in _lodStagedKeys)
                if (!_lodValidKeys.Contains(stagedKey))
                    removed.Add(stagedKey);

            foreach (TerrainChunkCoord key in removed)
                _lodStagedKeys.Remove(key);

            RebuildRootCommandGroups(
                revision,
                maximumLod,
                _pendingAtomicPublicationBounds.Count > 0
                    ? _pendingAtomicPublicationBounds
                    : null);
            _atomicPublicationGroupingRevision =
                _pendingAtomicPublicationBounds.Count > 0 ? revision : long.MinValue;
        }
        else if (_pendingAtomicPublicationBounds.Count > 0 &&
                 _atomicPublicationGroupingRevision != revision)
        {
            // A topology-preserving local edit does not advance the selector
            // revision, but its neighboring roots must still swap as one unit.
            RebuildRootPublicationGroups(maximumLod, _pendingAtomicPublicationBounds);
            _atomicPublicationGroupingRevision = revision;
        }

        _lodCoordinator.EnqueueSnapshotBatch(
            _world,
            Math.Clamp(maxNodesPerFrame, 1, 64),
            Math.Clamp(captureBudgetMs, 0.1d, 8.0d));

        var updated = new List<TerrainSurfacePacket>(MaxLodGpuUploadsPerFrame);
        _lodCoordinator.DrainCompleted(
            _world,
            (packet, rendererKey) =>
            {
                TerrainSurfacePacket surface = TerrainLodPacketAdapter.ToSurfacePacket(
                    packet, rendererKey);
                surface.PreparedGpuMesh = packet.PreparedGpuMesh;
                _lodStagedKeys.Add(surface.Chunk);
                _lodValidKeys.Add(surface.Chunk);
                updated.Add(surface);
            },
            maxResults: Math.Min(
                Math.Clamp(maxNodesPerFrame, 1, 64),
                MaxLodGpuUploadsPerFrame));

        bool coverageChanged =
            _lodCoordinator.SelectedSourceVersion == _world.Version &&
            ApplyReadyRootCoverage(
                revision, packetGeneration, maximumLod, removed);

        if (_pendingAtomicPublicationBounds.Count > 0 &&
            _lodCoordinator.SelectedSourceVersion == _world.Version &&
            _atomicPublicationGroupingRevision == revision &&
            AreAtomicEditRootsApplied(revision, packetGeneration, maximumLod))
        {
            _pendingAtomicPublicationBounds.Clear();
            _atomicPublicationGroupingRevision = long.MinValue;
        }

        RetireSynchronizedFastLodEdits(revision, packetGeneration, maximumLod);

        if (coverageChanged)
            TerrainDiagnostics.Meshing(
                $"LOD_ROOT_COVERAGE_PUBLISH revision={revision} " +
                $"packetGeneration={packetGeneration} active={_activeLodChunks.Length} " +
                $"stagedUploads={updated.Count} removed={removed.Count} " +
                $"readyRoots={_lodAppliedRootTokens.Count}/{_lodCommandsByRoot.Count}");

        return updated.Count == 0 && removed.Count == 0
            ? TerrainSurfaceChangeSet.Empty
            : new TerrainSurfaceChangeSet(updated.ToArray(), removed.ToArray());
    }

    private void RebuildRootCommandGroups(
        long revision,
        int maximumLod,
        List<TerrainSampleBounds>? atomicEditBounds)
    {
        foreach (List<TerrainLodDrawCommand> commands in _lodCommandsByRoot.Values)
        {
            commands.Clear();
            _lodCommandListPool.Add(commands);
        }
        _lodCommandsByRoot.Clear();

        foreach (TerrainLodDrawCommand command in _lodCoordinator.Commands)
        {
            TerrainLodRootKey root = TerrainLodPacketAdapter.GetRootKey(
                command.Node, maximumLod);
            if (!_lodCommandsByRoot.TryGetValue(root, out List<TerrainLodDrawCommand>? commands))
            {
                int lastPooled = _lodCommandListPool.Count - 1;
                if (lastPooled >= 0)
                {
                    commands = _lodCommandListPool[lastPooled];
                    _lodCommandListPool.RemoveAt(lastPooled);
                }
                else
                {
                    commands = new List<TerrainLodDrawCommand>(16);
                }

                _lodCommandsByRoot.Add(root, commands);
            }

            commands.Add(command);
        }

        // Publication groups must cover the union of the new selection and
        // the previously active coverage. A root can disappear from the new
        // selector command set when it is classified as surface-free; without
        // an empty target entry, its old GPU meshes would never enter the
        // root-wise removal pass and would remain drawn over neighboring LODs.
        int retiredOnlyRoots = 0;
        foreach (TerrainChunkCoord activeKey in _activeLodChunks)
        {
            if (!TerrainLodPacketAdapter.TryDecodeRendererKey(
                    activeKey, out TerrainLodDrawCommand activeCommand) ||
                !TerrainLodPacketAdapter.IsNodeWithinMaximumLod(
                    activeCommand.Node, maximumLod))
                continue;

            TerrainLodRootKey activeRoot =
                TerrainLodPacketAdapter.GetRootKey(activeCommand.Node, maximumLod);
            if (_lodCommandsByRoot.ContainsKey(activeRoot))
                continue;

            int lastPooled = _lodCommandListPool.Count - 1;
            List<TerrainLodDrawCommand> emptyCommands = lastPooled >= 0
                ? _lodCommandListPool[lastPooled]
                : new List<TerrainLodDrawCommand>(0);
            if (lastPooled >= 0)
                _lodCommandListPool.RemoveAt(lastPooled);
            emptyCommands.Clear();
            _lodCommandsByRoot.Add(activeRoot, emptyCommands);
            retiredOnlyRoots++;
        }

        _lodGroupedRevision = revision;
        RebuildRootPublicationGroups(maximumLod, atomicEditBounds);
        if (retiredOnlyRoots > 0)
            TerrainDiagnostics.Meshing(
                $"LOD_RETIRED_ONLY_ROOTS revision={revision} count={retiredOnlyRoots} " +
                $"activeCoverage={_activeLodChunks.Length} targetRoots={_lodCommandsByRoot.Count}");
    }

    private void RebuildRootPublicationGroups(
        int maximumLod,
        List<TerrainSampleBounds>? atomicEditBounds)
    {
        _lodPublicationParents.Clear();
        _lodPublicationRanks.Clear();
        _lodPublicationGroupIndices.Clear();
        foreach (List<TerrainLodRootKey> group in _lodPublicationGroups)
        {
            group.Clear();
            _lodPublicationGroupPool.Add(group);
        }
        _lodPublicationGroups.Clear();

        foreach (TerrainLodRootKey root in _lodCommandsByRoot.Keys)
        {
            _lodPublicationParents.Add(root, root);
            _lodPublicationRanks.Add(root, 0);
        }

        if (_lodPublicationParents.Count == 0)
            return;

        bool checkpointRootGrouping = !_rootGroupCheckpointWritten;
        if (checkpointRootGrouping)
        {
            TerrainDiagnostics.Checkpoint(
                $"LOD_ROOT_GROUPS_BEGIN revision={_lodGroupedRevision} " +
                $"roots={_lodCommandsByRoot.Count} active={_activeLodChunks.Length}");
        }

        int transitionDependencies = 0;

        TerrainLodRootKey FindRoot(TerrainLodRootKey root)
        {
            TerrainLodRootKey current = root;
            while (true)
            {
                TerrainLodRootKey parent = _lodPublicationParents[current];
                if (parent == current)
                    return current;

                TerrainLodRootKey grandParent = _lodPublicationParents[parent];
                _lodPublicationParents[current] = grandParent;
                current = grandParent;
            }
        }

        void JoinRoots(TerrainLodRootKey a, TerrainLodRootKey b)
        {
            if (!_lodPublicationParents.ContainsKey(a) ||
                !_lodPublicationParents.ContainsKey(b))
                return;

            TerrainLodRootKey rootA = FindRoot(a);
            TerrainLodRootKey rootB = FindRoot(b);
            if (rootA == rootB)
                return;

            byte rankA = _lodPublicationRanks[rootA];
            byte rankB = _lodPublicationRanks[rootB];
            if (rankA < rankB)
            {
                (rootA, rootB) = (rootB, rootA);
                (rankA, rankB) = (rankB, rankA);
            }

            _lodPublicationParents[rootB] = rootA;
            if (rankA == rankB)
                _lodPublicationRanks[rootA] = (byte)(rankA + 1);
        }

        void AddTransitionDependencies(TerrainLodDrawCommand command)
        {
            TerrainLodRootKey root =
                TerrainLodPacketAdapter.GetRootKey(command.Node, maximumLod);

            for (int faceIndex = 0; faceIndex < 6; faceIndex++)
            {
                if (!TerrainLodPacketAdapter.TryGetTransitionNeighbourRoot(
                        command, maximumLod, (TerrainCubeFace)faceIndex,
                        out TerrainLodRootKey neighbour))
                    continue;

                if (!_lodPublicationParents.ContainsKey(neighbour))
                    continue;

                JoinRoots(root, neighbour);
                transitionDependencies++;
            }
        }

        // Target transitions must be published with both sides of their seam.
        foreach (List<TerrainLodDrawCommand> commands in _lodCommandsByRoot.Values)
            foreach (TerrainLodDrawCommand command in commands)
                AddTransitionDependencies(command);

        // Keep old transition neighbours together while replacing a camera LOD
        // selection. Otherwise one side could switch first and expose a seam.
        foreach (TerrainChunkCoord key in _activeLodChunks)
        {
            if (TerrainLodPacketAdapter.TryDecodeRendererKey(
                    key, out TerrainLodDrawCommand activeCommand) &&
                TerrainLodPacketAdapter.IsNodeWithinMaximumLod(
                    activeCommand.Node, maximumLod))
                AddTransitionDependencies(activeCommand);
        }

        // A density edit can cross an ordinary same-LOD root boundary too.
        // Publish all roots touched by one edit (plus the maximum LOD halo) as
        // one group, otherwise one side can expose the new SDF before its neighbor.
        int editAtomicRoots = 0;
        if (atomicEditBounds is not null)
        {
            int rootSize = 32 << maximumLod;
            int padding = 2 << maximumLod;
            foreach (TerrainSampleBounds editBounds in atomicEditBounds)
            {
                if (editBounds.IsEmpty)
                    continue;

                int minX = Math.Max(0, (editBounds.MinX - padding) / rootSize);
                int minY = Math.Max(0, (editBounds.MinY - padding) / rootSize);
                int minZ = Math.Max(0, (editBounds.MinZ - padding) / rootSize);
                int maxX = (int)Math.Max(0L, ((long)editBounds.MaxX + padding) / rootSize);
                int maxY = (int)Math.Max(0L, ((long)editBounds.MaxY + padding) / rootSize);
                int maxZ = (int)Math.Max(0L, ((long)editBounds.MaxZ + padding) / rootSize);

                TerrainLodRootKey? first = null;
                for (int z = minZ; z <= maxZ; z++)
                for (int y = minY; y <= maxY; y++)
                for (int x = minX; x <= maxX; x++)
                {
                    TerrainLodRootKey root = new(x, y, z);
                    if (!_lodPublicationParents.ContainsKey(root))
                        continue;

                    if (first is TerrainLodRootKey anchor)
                        JoinRoots(anchor, root);
                    else
                        first = root;

                    editAtomicRoots++;
                }
            }
        }

        int maximumGroupSize = 0;
        foreach (TerrainLodRootKey root in _lodCommandsByRoot.Keys)
        {
            TerrainLodRootKey representative = FindRoot(root);
            if (!_lodPublicationGroupIndices.TryGetValue(
                    representative, out int groupIndex))
            {
                groupIndex = _lodPublicationGroups.Count;
                _lodPublicationGroupIndices.Add(representative, groupIndex);
                int lastPooled = _lodPublicationGroupPool.Count - 1;
                List<TerrainLodRootKey> createdGroup = lastPooled >= 0
                    ? _lodPublicationGroupPool[lastPooled]
                    : new List<TerrainLodRootKey>(2);
                if (lastPooled >= 0)
                    _lodPublicationGroupPool.RemoveAt(lastPooled);
                _lodPublicationGroups.Add(createdGroup);
            }

            _lodPublicationGroupIndices[root] = groupIndex;
            List<TerrainLodRootKey> group = _lodPublicationGroups[groupIndex];
            group.Add(root);
            maximumGroupSize = Math.Max(maximumGroupSize, group.Count);
        }

        TerrainDiagnostics.Meshing(
            $"LOD_ROOT_PUBLICATION_GROUPS revision={_lodGroupedRevision} " +
            $"roots={_lodCommandsByRoot.Count} groups={_lodPublicationGroups.Count} " +
            $"transitionDependencies={transitionDependencies} editAtomicRoots={editAtomicRoots} " +
            $"maxGroupRoots={maximumGroupSize}");

        if (checkpointRootGrouping)
        {
            TerrainDiagnostics.Checkpoint(
                $"LOD_ROOT_GROUPS_END revision={_lodGroupedRevision} " +
                $"roots={_lodCommandsByRoot.Count} groups={_lodPublicationGroups.Count} " +
                $"transitionDependencies={transitionDependencies} editAtomicRoots={editAtomicRoots} " +
                $"maxGroupRoots={maximumGroupSize}");
            _rootGroupCheckpointWritten = true;
        }
    }

    private bool ApplyReadyRootCoverage(
        long revision,
        int packetGeneration,
        int maximumLod,
        List<TerrainChunkCoord> removed)
    {
        if (_lodGroupedRevision != revision || _lodCommandsByRoot.Count == 0)
            return false;

        bool hasTooCoarseActiveKey = false;
        foreach (TerrainChunkCoord key in _activeLodChunks)
        {
            if (TerrainLodPacketAdapter.TryDecodeRendererKey(
                    key, out TerrainLodDrawCommand activeCommand) &&
                activeCommand.Node.Lod > maximumLod)
            {
                hasTooCoarseActiveKey = true;
                break;
            }
        }

        // Decreasing maximum LOD makes one old active node span several new roots.
        // Do one atomic replacement in this exceptional case; otherwise root-wise
        // publication would overlap the old coarse node with its new children.
        if (hasTooCoarseActiveKey)
        {
            if (!_lodCoordinator.IsReady)
                return false;

            foreach (TerrainChunkCoord oldKey in _activeLodChunks)
                if (!removed.Contains(oldKey))
                    removed.Add(oldKey);

            _lodActiveHashes.Clear();
            _lodActiveGeometryStats.Clear();
            _lodActiveVertices = 0;
            _lodActiveTriangles = 0;
            _activeLodChunks = [];
            _lodAppliedRootTokens.Clear();

            var nextActive = new HashSet<TerrainChunkCoord>();
            foreach ((TerrainLodRootKey root, List<TerrainLodDrawCommand> commands) in _lodCommandsByRoot)
            {
                foreach (TerrainLodDrawCommand command in commands)
                {
                    if (!_lodCoordinator.TryGetCachedGeometry(
                            command, out TerrainLodCachedGeometry geometry) ||
                        !geometry.HasSurface)
                        continue;

                    nextActive.Add(geometry.RendererKey);
                    _lodActiveHashes[geometry.RendererKey] = geometry.GeometryHash;
                    _lodActiveGeometryStats[geometry.RendererKey] =
                        (geometry.VertexCount, geometry.TriangleCount);
                    _lodActiveVertices += geometry.VertexCount;
                    _lodActiveTriangles += geometry.TriangleCount;
                    _lodStagedKeys.Remove(geometry.RendererKey);
                }

                _lodAppliedRootTokens[root] = (revision, packetGeneration);
            }

            _activeLodChunks = nextActive.Count == 0 ? [] : nextActive.ToArray();
            _appliedLodRevision = revision;
            _appliedPacketGeneration = packetGeneration;
            return true;
        }

        HashSet<TerrainChunkCoord>? activeKeys = null;
        bool activeIndexBuilt = false;
        bool activeSetChanged = false;
        bool changed = false;

        foreach (List<TerrainLodRootKey> roots in _lodPublicationGroups)
        {
            bool alreadyApplied = true;
            foreach (TerrainLodRootKey root in roots)
            {
                if (_lodAppliedRootTokens.TryGetValue(root, out var applied) &&
                    applied.Revision == revision &&
                    applied.PacketGeneration == packetGeneration)
                    continue;

                alreadyApplied = false;
                break;
            }

            if (alreadyApplied)
                continue;

            bool ready = true;
            foreach (TerrainLodRootKey root in roots)
            {
                foreach (TerrainLodDrawCommand command in _lodCommandsByRoot[root])
                {
                    if (_lodCoordinator.TryGetCachedGeometry(command, out _))
                        continue;

                    ready = false;
                    break;
                }

                if (!ready)
                    break;
            }

            if (!ready)
                continue;

            _rootDesiredKeys.Clear();
            foreach (TerrainLodRootKey root in roots)
            foreach (TerrainLodDrawCommand command in _lodCommandsByRoot[root])
            {
                if (_lodCoordinator.TryGetCachedGeometry(
                        command, out TerrainLodCachedGeometry geometry) &&
                    geometry.HasSurface)
                    _rootDesiredKeys.Add(geometry.RendererKey);
            }

            HashSet<TerrainChunkCoord> currentActive =
                activeKeys ??= new HashSet<TerrainChunkCoord>(_activeLodChunks);

            // Build this index once per publication pass. It changes the old
            // O(readyRoots * activeChunks) scan into O(activeChunks + readyChunks).
            if (!activeIndexBuilt)
            {
                foreach (List<TerrainChunkCoord> bucket in _activeLodKeysByRoot.Values)
                    bucket.Clear();

                foreach (TerrainChunkCoord activeKey in currentActive)
                {
                    if (!TerrainLodPacketAdapter.TryDecodeRendererKey(
                            activeKey, out TerrainLodDrawCommand activeCommand))
                        continue;

                    TerrainLodRootKey activeRoot =
                        TerrainLodPacketAdapter.GetRootKey(
                            activeCommand.Node, maximumLod);
                    if (!_activeLodKeysByRoot.TryGetValue(
                            activeRoot, out List<TerrainChunkCoord>? bucket))
                    {
                        bucket = new List<TerrainChunkCoord>(8);
                        _activeLodKeysByRoot.Add(activeRoot, bucket);
                    }

                    bucket.Add(activeKey);
                }

                activeIndexBuilt = true;
            }

            _rootActiveKeys.Clear();
            foreach (TerrainLodRootKey root in roots)
            {
                if (_activeLodKeysByRoot.TryGetValue(
                        root, out List<TerrainChunkCoord>? bucket))
                    _rootActiveKeys.AddRange(bucket);
            }

            foreach (TerrainChunkCoord oldKey in _rootActiveKeys)
            {
                if (_rootDesiredKeys.Contains(oldKey) ||
                    !currentActive.Remove(oldKey))
                    continue;

                _lodActiveHashes.Remove(oldKey);
                if (_lodActiveGeometryStats.Remove(
                        oldKey, out (int Vertices, int Triangles) oldStats))
                {
                    _lodActiveVertices -= oldStats.Vertices;
                    _lodActiveTriangles -= oldStats.Triangles;
                }

                if (!removed.Contains(oldKey))
                    removed.Add(oldKey);
                activeSetChanged = true;
                changed = true;
            }

            foreach (TerrainLodRootKey root in roots)
            foreach (TerrainLodDrawCommand command in _lodCommandsByRoot[root])
            {
                if (!_lodCoordinator.TryGetCachedGeometry(
                        command, out TerrainLodCachedGeometry geometry) ||
                    !geometry.HasSurface)
                    continue;

                TerrainChunkCoord key = geometry.RendererKey;
                if (currentActive.Add(key))
                {
                    activeSetChanged = true;
                    changed = true;
                }

                if (_lodActiveHashes.TryGetValue(key, out ulong oldHash) &&
                    oldHash == geometry.GeometryHash)
                    continue;

                _lodActiveHashes[key] = geometry.GeometryHash;
                changed = true;
                if (_lodActiveGeometryStats.TryGetValue(key, out var oldStats))
                {
                    _lodActiveVertices -= oldStats.Vertices;
                    _lodActiveTriangles -= oldStats.Triangles;
                }

                _lodActiveGeometryStats[key] =
                    (geometry.VertexCount, geometry.TriangleCount);
                _lodActiveVertices += geometry.VertexCount;
                _lodActiveTriangles += geometry.TriangleCount;
            }

            foreach (TerrainLodRootKey root in roots)
                _lodAppliedRootTokens[root] = (revision, packetGeneration);

            foreach (TerrainChunkCoord activeKey in _rootDesiredKeys)
                _lodStagedKeys.Remove(activeKey);
        }

        if (activeKeys is not null && activeSetChanged)
            _activeLodChunks = activeKeys.Count == 0 ? [] : activeKeys.ToArray();

        bool allRootsApplied = true;
        foreach (TerrainLodRootKey root in _lodCommandsByRoot.Keys)
        {
            if (_lodAppliedRootTokens.TryGetValue(root, out var applied) &&
                applied.Revision == revision &&
                applied.PacketGeneration == packetGeneration)
                continue;

            allRootsApplied = false;
            break;
        }

        if (allRootsApplied)
        {
            _appliedLodRevision = revision;
            _appliedPacketGeneration = packetGeneration;
        }

        return changed;
    }

    private static TerrainSampleBounds MergeSampleBounds(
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

    private bool AreAtomicEditRootsApplied(
        long revision,
        int packetGeneration,
        int maximumLod)
    {
        int rootSize = 32 << maximumLod;
        int padding = 2 << maximumLod;

        foreach (TerrainSampleBounds editBounds in _pendingAtomicPublicationBounds)
        {
            if (editBounds.IsEmpty)
                continue;

            int minX = Math.Max(0, (editBounds.MinX - padding) / rootSize);
            int minY = Math.Max(0, (editBounds.MinY - padding) / rootSize);
            int minZ = Math.Max(0, (editBounds.MinZ - padding) / rootSize);
            int maxX = (int)Math.Max(0L, ((long)editBounds.MaxX + padding) / rootSize);
            int maxY = (int)Math.Max(0L, ((long)editBounds.MaxY + padding) / rootSize);
            int maxZ = (int)Math.Max(0L, ((long)editBounds.MaxZ + padding) / rootSize);

            for (int z = minZ; z <= maxZ; z++)
            for (int y = minY; y <= maxY; y++)
            for (int x = minX; x <= maxX; x++)
            {
                TerrainLodRootKey root = new(x, y, z);
                if (!_lodCommandsByRoot.ContainsKey(root))
                    continue;

                if (!_lodAppliedRootTokens.TryGetValue(root, out var applied) ||
                    applied.Revision != revision ||
                    applied.PacketGeneration != packetGeneration)
                    return false;
            }
        }

        return true;
    }

    private void InvalidateRootCoverageForBounds(in TerrainSampleBounds changedBounds)
    {
        if (_lodAppliedRootTokens.Count == 0)
            return;

        int rootSize = 32 << _lastMaximumLod;
        int padding = 2 << _lastMaximumLod;
        int minX = Math.Max(0, (changedBounds.MinX - padding) / rootSize);
        int minY = Math.Max(0, (changedBounds.MinY - padding) / rootSize);
        int minZ = Math.Max(0, (changedBounds.MinZ - padding) / rootSize);
        int maxX = (int)Math.Max(0L, ((long)changedBounds.MaxX + padding) / rootSize);
        int maxY = (int)Math.Max(0L, ((long)changedBounds.MaxY + padding) / rootSize);
        int maxZ = (int)Math.Max(0L, ((long)changedBounds.MaxZ + padding) / rootSize);

        for (int z = minZ; z <= maxZ; z++)
        for (int y = minY; y <= maxY; y++)
        for (int x = minX; x <= maxX; x++)
            _lodAppliedRootTokens.Remove(new TerrainLodRootKey(x, y, z));
    }

    public bool ApplyBrush(
        ITerrainBrush brush,
        in TerrainBrushStroke stroke,
        out TerrainSampleBounds changedBounds)
    {
        ArgumentNullException.ThrowIfNull(brush);
        long started = Stopwatch.GetTimestamp();
        changedBounds = _world.GetBrushSampleBounds(stroke);
        if (changedBounds.IsEmpty)
            return false;

        long id = ++_nextFastLodEditId;
        var operation = new TerrainPendingBrushEdit(id, brush, stroke);
        _pendingBrushEdits.AddLast(operation);
        _fastLodEdits.Add(new TerrainFastLodEdit(
            id, brush.FastLodMode, stroke, changedBounds, CommittedSourceVersion: 0));
        PublishFastLodEdits();

        TerrainDiagnostics.Editor(
            $"FAST_LOD_EDIT_QUEUED id={id} brush={brush.Name} sourceVersion={_world.Version} " +
            $"bounds={changedBounds} queued={_pendingBrushEdits.Count + (_pendingBrushBuild is null ? 0 : 1)} " +
            $"elapsed={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}ms");
        return true;
    }

    private void PublishFastLodEdits()
    {
        _fastLodEditsSnapshot = _fastLodEdits.ToArray();
        _fastLodEditRevision++;
    }

    private void ProcessPendingBrushEdits()
    {
        if (_pendingBrushBuild is { IsCompleted: true } completed)
        {
            _pendingBrushBuild = null;
            bool hasResult = false;
            TerrainBrushEditBuildResult result = default;
            try
            {
                result = completed.GetAwaiter().GetResult();
                hasResult = true;
            }
            catch (Exception exception)
            {
                RemoveFastLodEdit(_activeBrushEdit.Id);
                PublishFastLodEdits();
                TerrainDiagnostics.Editor(
                    $"FAST_LOD_EDIT_FAILED id={_activeBrushEdit.Id} " +
                    $"brush={_activeBrushEdit.Brush.Name} error={exception.Message}");
            }

            if (hasResult)
            {
                if (result.ExpectedVersion != _world.Version)
                {
                    _pendingBrushEdits.AddFirst(_activeBrushEdit);
                    TerrainDiagnostics.Editor(
                        $"FAST_LOD_EDIT_REBASE id={_activeBrushEdit.Id} " +
                        $"expected={result.ExpectedVersion} actual={_world.Version}");
                }
                else if (result.ChangedBounds.IsEmpty)
                {
                    RemoveFastLodEdit(result.Id);
                    PublishFastLodEdits();
                    TerrainDiagnostics.Editor(
                        $"FAST_LOD_EDIT_NO_CHANGE id={result.Id} brush={_activeBrushEdit.Brush.Name}");
                }
                else if (!_world.TryCommitEditFork(
                    result.Fork,
                    result.ChangedBounds,
                    result.ExpectedVersion,
                    out long committedVersion))
                {
                    _pendingBrushEdits.AddFirst(_activeBrushEdit);
                    TerrainDiagnostics.Editor(
                        $"FAST_LOD_EDIT_REBASE id={_activeBrushEdit.Id} " +
                        $"expected={result.ExpectedVersion} actual={_world.Version}");
                }
                else
                {
                    for (int i = 0; i < _fastLodEdits.Count; i++)
                    {
                        if (_fastLodEdits[i].Id != result.Id)
                            continue;

                        _fastLodEdits[i] = _fastLodEdits[i] with
                        {
                            SampleBounds = result.ChangedBounds,
                            CommittedSourceVersion = committedVersion
                        };
                        break;
                    }

                    InvalidateVisibleTiles(result.ChangedBounds);
                    _pendingLodRootInvalidationBounds = MergeSampleBounds(
                        _pendingLodRootInvalidationBounds, result.ChangedBounds);
                    _pendingAtomicPublicationBounds.Add(result.ChangedBounds);
                    _atomicPublicationGroupingRevision = long.MinValue;
                    _lodCoordinator.InvalidateBounds(
                        result.ChangedBounds, committedVersion, _lodActiveHashes);

                    _recentEditMarkers.Add(new TerrainEditMarker(
                        _activeBrushEdit.Stroke.Center,
                        _activeBrushEdit.Stroke.RadiusMeters,
                        result.ChangedBounds,
                        _activeBrushEdit.Brush.Name,
                        committedVersion));
                    if (_recentEditMarkers.Count > 12)
                        _recentEditMarkers.RemoveAt(0);

                    _editMarkerRevision++;
                    _editMarkerPacket = null;
                    PublishFastLodEdits();

                    TerrainDiagnostics.Editor(
                        $"FAST_LOD_EDIT_COMMITTED id={result.Id} brush={_activeBrushEdit.Brush.Name} " +
                        $"version={result.ExpectedVersion}->{committedVersion} bounds={result.ChangedBounds}; " +
                        "waiting for LOD coverage");
                }
            }

            _activeBrushEdit = default;
        }

        if (_pendingBrushBuild is not null || _pendingBrushEdits.First is null)
            return;

        _activeBrushEdit = _pendingBrushEdits.First.Value;
        _pendingBrushEdits.RemoveFirst();
        long expectedVersion = _world.Version;
        TerrainWorldData fork = _world.CreateEditFork();
        TerrainPendingBrushEdit operation = _activeBrushEdit;

        // Only the fork is mutated on the worker; live world reads remain stable.
        _pendingBrushBuild = Task.Run(() =>
            new TerrainBrushEditBuildResult(
                operation.Id,
                expectedVersion,
                fork,
                operation.Brush.Apply(fork, operation.Stroke)));
    }

    private void RemoveFastLodEdit(long id)
    {
        for (int i = _fastLodEdits.Count - 1; i >= 0; i--)
            if (_fastLodEdits[i].Id == id)
                _fastLodEdits.RemoveAt(i);
    }

    private void RetireSynchronizedFastLodEdits(
        long revision,
        int packetGeneration,
        int maximumLod)
    {
        if (_fastLodEdits.Count == 0 || _lodCommandsByRoot.Count == 0)
            return;

        int rootSize = 32 << maximumLod;
        int padding = 2 << maximumLod;
        _fastLodRetireIds.Clear();

        foreach (TerrainFastLodEdit edit in _fastLodEdits)
        {
            if (edit.CommittedSourceVersion <= 0 || edit.SampleBounds.IsEmpty)
                continue;

            TerrainSampleBounds bounds = edit.SampleBounds;
            int minX = Math.Max(0, bounds.MinX - padding) / rootSize;
            int minY = Math.Max(0, bounds.MinY - padding) / rootSize;
            int minZ = Math.Max(0, bounds.MinZ - padding) / rootSize;
            int maxX = (int)Math.Max(0L, ((long)bounds.MaxX + padding) / rootSize);
            int maxY = (int)Math.Max(0L, ((long)bounds.MaxY + padding) / rootSize);
            int maxZ = (int)Math.Max(0L, ((long)bounds.MaxZ + padding) / rootSize);

            bool foundRoot = false;
            bool ready = true;
            for (int z = minZ; z <= maxZ && ready; z++)
            for (int y = minY; y <= maxY && ready; y++)
            for (int x = minX; x <= maxX; x++)
            {
                var root = new TerrainLodRootKey(x, y, z);
                if (!_lodCommandsByRoot.ContainsKey(root))
                    continue;

                foundRoot = true;
                if (!_lodAppliedRootTokens.TryGetValue(root, out var token) ||
                    token.Revision != revision ||
                    token.PacketGeneration != packetGeneration)
                {
                    ready = false;
                    break;
                }
            }

            if (ready &&
                (foundRoot || _lodCoordinator.IsReady) &&
                _lodCoordinator.IsBoundsReadyAtSourceVersion(
                    bounds, edit.CommittedSourceVersion))
                _fastLodRetireIds.Add(edit.Id);
        }

        if (_fastLodRetireIds.Count == 0)
            return;

        for (int i = _fastLodEdits.Count - 1; i >= 0; i--)
        {
            TerrainFastLodEdit edit = _fastLodEdits[i];
            if (!_fastLodRetireIds.Contains(edit.Id))
                continue;

            _fastLodEdits.RemoveAt(i);
            TerrainDiagnostics.Editor(
                $"FAST_LOD_EDIT_RECONCILED id={edit.Id} " +
                $"sourceVersion={edit.CommittedSourceVersion} coverageRevision={revision}");
        }

        PublishFastLodEdits();
    }

    public TerrainSurfaceChangeSet UpdateDetail(
        Vector3 cameraTarget,
        float cameraDistance,
        float cameraPitch,
        float cameraYaw = 0f,
        float aspectRatio = 16f / 9f,
        bool forceDetail = false,
        bool editingActive = false)
    {
        _ = forceDetail;
        _ = editingActive;

        var updated = new List<TerrainSurfacePacket>();
        var removed = new List<TerrainChunkCoord>();

        if (_pendingDetailBuild is { IsCompleted: true } completedBuild)
        {
            completedBuild.GetAwaiter().GetResult();
            _pendingDetailBuild = null;
        }

        DrainCompletedDetailTiles(updated, removed);

        float safeAspect = float.IsFinite(aspectRatio)
            ? Math.Clamp(aspectRatio, 0.5f, 4f)
            : 16f / 9f;
        // Full-world residency: camera motion must never shrink or restart
        // the terrain coverage window. Camera state affects only build priority.
        const int targetTileX = 0;
        const int targetTileZ = 0;
        int targetRadiusTiles = GetFullWorldRadiusTiles(_world);

        // Residency is spatial, not directional. Camera rotation and small
        // target/pitch changes must not restart an in-flight tile capture.
        bool viewChanged = _detailCenterTileX == int.MinValue;

        if (viewChanged)
        {
            TerrainChunkCoord[] nextCoordinates = BuildDetailCoordinates(
                cameraTarget, cameraYaw, cameraPitch, cameraDistance, safeAspect,
                targetTileX, targetTileZ, targetRadiusTiles);
            var nextSet = new HashSet<TerrainChunkCoord>(nextCoordinates);

            for (int i = updated.Count - 1; i >= 0; i--)
                if (!nextSet.Contains(updated[i].Chunk))
                    updated.RemoveAt(i);

            TerrainDiagnostics.Meshing(
                $"WORLD_COVERAGE_INIT tiles={nextCoordinates.Length} tileExtent={targetRadiusTiles} " +
                $"yaw={cameraYaw:0.00} pitch={cameraPitch:0.00} " +
                $"distance={cameraDistance:0.0}m aspect={safeAspect:0.###}");

            foreach (TerrainChunkCoord coordinate in _detailCoordinates)
            {
                if (nextSet.Contains(coordinate))
                    continue;

                if (_detailPackets.Remove(coordinate))
                    removed.Add(coordinate);

                _knownDetailTiles.Remove(coordinate);
                _dirtyDetailTiles.Remove(coordinate);
                _tileGenerations.Remove(coordinate);
            }

            _pendingCaptureBatch = null;
            _nextDetailCoordinateIndex = 0;
            _detailCoordinates = nextCoordinates;
            _desiredDetailTiles = nextSet;
            _detailCenterTileX = targetTileX;
            _detailCenterTileZ = targetTileZ;
            _detailRadiusTiles = targetRadiusTiles;
        }

        ScheduleMissingDetailTiles();
        return new TerrainSurfaceChangeSet(updated.ToArray(), removed.ToArray());
    }

    private void DrainCompletedDetailTiles(
        List<TerrainSurfacePacket> updated,
        List<TerrainChunkCoord> removed)
    {
        int published = 0;
        int packets = 0;
        int stale = 0;
        int dequeued = 0;

        while (dequeued < MaxPublishedTilesPerFrame &&
               _completedDetailTiles.TryDequeue(out TerrainTileBuildResult result))
        {
            dequeued++;
            if (!_desiredDetailTiles.Contains(result.Coordinate))
                continue;

            bool isStale =
                result.Generation != GetTileGeneration(result.Coordinate) ||
                result.SourceVersion != _world.Version;
            if (isStale)
            {
                stale++;
                _dirtyDetailTiles.Add(result.Coordinate);
                if (!_detailPackets.ContainsKey(result.Coordinate))
                    _knownDetailTiles.Remove(result.Coordinate);
                _nextDetailCoordinateIndex = 0;
                continue;
            }

            published++;
            _knownDetailTiles.Add(result.Coordinate);
            _dirtyDetailTiles.Remove(result.Coordinate);

            if (result.Packet is null)
            {
                if (_detailPackets.Remove(result.Coordinate))
                    removed.Add(result.Coordinate);
                continue;
            }

            bool geometryChanged =
                !_detailPackets.TryGetValue(result.Coordinate, out TerrainSurfacePacket? previous) ||
                previous.GeometryHash != result.Packet.GeometryHash;
            _detailPackets[result.Coordinate] = result.Packet;
            if (geometryChanged)
            {
                packets++;
                updated.Add(result.Packet);
            }
        }

        if (published > 0 || stale > 0)
        {
            TerrainDiagnostics.Meshing(
                $"WORLD_TILE_PUBLISH dequeued={dequeued} completed={published} " +
                $"packets={packets} stale={stale} resident={_detailPackets.Count} " +
                $"known={_knownDetailTiles.Count}/{_detailCoordinates.Length}");
        }
    }

    private void InvalidateVisibleTiles(TerrainSampleBounds changed)
    {
        TerrainSampleBounds bounds = changed.Expand(
            Math.Max(TerrainGrid.AdaptiveHierarchyHaloSamples, TerrainGrid.MesherHalo));
        int minTileX = Math.Clamp(bounds.MinX, 0, _world.WidthCells - 1) / TerrainGrid.RenderTileCells;
        int minTileZ = Math.Clamp(bounds.MinZ, 0, _world.DepthCells - 1) / TerrainGrid.RenderTileCells;
        int maxTileX = Math.Clamp(bounds.MaxX, 0, _world.WidthCells - 1) / TerrainGrid.RenderTileCells;
        int maxTileZ = Math.Clamp(bounds.MaxZ, 0, _world.DepthCells - 1) / TerrainGrid.RenderTileCells;

        int minTileY = Math.Clamp(bounds.MinY, 0, _world.HeightCells - 1) /
            TerrainGrid.RenderTileCells;
        int maxTileY = Math.Clamp(bounds.MaxY, 0, _world.HeightCells - 1) /
            TerrainGrid.RenderTileCells;

        for (int z = minTileZ; z <= maxTileZ; z++)
        for (int y = minTileY; y <= maxTileY; y++)
        for (int x = minTileX; x <= maxTileX; x++)
        {
            var coordinate = new TerrainChunkCoord(x, y, z);
            if (!_desiredDetailTiles.Contains(coordinate))
                continue;

            _tileGenerations[coordinate] = ++_nextTileGeneration;
            _dirtyDetailTiles.Add(coordinate);
        }

        if (_dirtyDetailTiles.Count > 0)
        {
            _nextDetailCoordinateIndex = 0;
        }
    }

    private long GetTileGeneration(TerrainChunkCoord coordinate) =>
        _tileGenerations.TryGetValue(coordinate, out long generation) ? generation : 0;

    private void ScheduleMissingDetailTiles()
    {
        if (_pendingDetailBuild is not null ||
            !_completedDetailTiles.IsEmpty ||
            _detailCoordinates.Length == 0)
            return;

        if (_pendingCaptureBatch is null)
        {
            var coordinates = new List<TerrainChunkCoord>(MaxTilesPerBuildBatch);
            var generations = new List<long>(MaxTilesPerBuildBatch);
            int startIndex = _nextDetailCoordinateIndex;

            while (_nextDetailCoordinateIndex < _detailCoordinates.Length &&
                   coordinates.Count < MaxTilesPerBuildBatch)
            {
                TerrainChunkCoord coordinate = _detailCoordinates[_nextDetailCoordinateIndex++];
                if (_knownDetailTiles.Contains(coordinate) &&
                    !_dirtyDetailTiles.Contains(coordinate))
                    continue;

                if (!_tileGenerations.TryGetValue(coordinate, out long generation))
                {
                    generation = ++_nextTileGeneration;
                    _tileGenerations.Add(coordinate, generation);
                }

                coordinates.Add(coordinate);
                generations.Add(generation);
            }

            if (coordinates.Count == 0)
                return;

            TerrainChunkCoord[] tileCoordinates = coordinates.ToArray();
            long[] tileGenerations = generations.ToArray();
            TerrainBaseDensityCacheStatistics cacheBefore = _world.BaseDensityCacheStatistics;
            _pendingCaptureBatch = new TerrainCaptureBatch(
                tileCoordinates,
                tileGenerations,
                new TerrainTileSnapshot[tileCoordinates.Length],
                new double[tileCoordinates.Length],
                cacheBefore,
                _world.Version,
                startIndex);

            TerrainDiagnostics.Meshing(
                $"WORLD_BATCH_CAPTURE_START tiles={tileCoordinates.Length} " +
                $"windowIndex={startIndex}-{_nextDetailCoordinateIndex}/{_detailCoordinates.Length} " +
                $"version={_world.Version}");
        }

        TerrainCaptureBatch batch = _pendingCaptureBatch;
        if (batch.WorldVersion != _world.Version)
        {
            TerrainDiagnostics.Meshing(
                $"WORLD_BATCH_CAPTURE_RESTART reason=world-version " +
                $"captured={batch.NextIndex}/{batch.Coordinates.Length} " +
                $"snapshotVersion={batch.WorldVersion} currentVersion={_world.Version}");
            _nextDetailCoordinateIndex = Math.Min(
                _nextDetailCoordinateIndex, batch.StartCoordinateIndex);
            _pendingCaptureBatch = null;
            return;
        }

        long frameStarted = Stopwatch.GetTimestamp();
        int capturedThisFrame = 0;
        while (batch.NextIndex < batch.Coordinates.Length &&
               capturedThisFrame < MaxSnapshotsPerFrame)
        {
            int index = batch.NextIndex;
            long captureStarted = Stopwatch.GetTimestamp();
            batch.Snapshots[index] = _world.CaptureTile(batch.Coordinates[index]);
            double elapsedMs = Stopwatch.GetElapsedTime(captureStarted).TotalMilliseconds;
            batch.CaptureTimesMs[index] = elapsedMs;
            batch.CaptureWorkMs += elapsedMs;
            batch.NextIndex++;
            capturedThisFrame++;

            if ((capturedThisFrame & 7) == 0 &&
                Stopwatch.GetElapsedTime(frameStarted).TotalMilliseconds >= SnapshotCaptureBudgetMs)
                break;
        }

        batch.CaptureFrames++;
        if (batch.NextIndex < batch.Coordinates.Length)
            return;

        _pendingCaptureBatch = null;
        double captureSpanMs = Stopwatch.GetElapsedTime(batch.StartedAt).TotalMilliseconds;

        TerrainDiagnostics.Meshing(
            $"WORLD_BATCH_CAPTURE_READY tiles={batch.Coordinates.Length} " +
            $"frames={batch.CaptureFrames} work={batch.CaptureWorkMs:0.###}ms " +
            $"span={captureSpanMs:0.###}ms");

        TerrainDiagnostics.Meshing(
            $"WORLD_BATCH_BUILD_START mode=uniform-1m tiles={batch.Coordinates.Length} " +
            $"windowIndex={batch.StartCoordinateIndex}-{_nextDetailCoordinateIndex}/{_detailCoordinates.Length} " +
            $"workers={Math.Clamp(Environment.ProcessorCount - 1, 1, MaxConcurrentTileBuilds)} " +
            $"worldVersion={batch.WorldVersion} " +
            $"firstTiles={string.Join(",", batch.Coordinates.Take(8))}");

        _pendingDetailBuild = BuildDetailBatchAsync(
            batch.Coordinates,
            batch.Generations,
            batch.Snapshots,
            batch.CaptureTimesMs,
            _world,
            _adaptiveHierarchyCache,
            batch.CacheBefore,
            _completedDetailTiles);
    }

    private void RemoveAllDetailTiles(List<TerrainChunkCoord> removed)
    {
        foreach (TerrainChunkCoord coordinate in _detailCoordinates)
        {
            if (_detailPackets.Remove(coordinate))
                removed.Add(coordinate);

            _knownDetailTiles.Remove(coordinate);
            _dirtyDetailTiles.Remove(coordinate);
            _tileGenerations.Remove(coordinate);
        }

        _pendingCaptureBatch = null;
        _nextDetailCoordinateIndex = 0;
        _detailCoordinates = [];
        _desiredDetailTiles.Clear();
        _detailCenterTileX = int.MinValue;
        _detailCenterTileZ = int.MinValue;
        _detailRadiusTiles = int.MinValue;
    }

    internal static int GetFullWorldRadiusTiles(TerrainWorldData world) =>
        Math.Max(
            (world.WidthCells + TerrainGrid.RenderTileCells - 1) / TerrainGrid.RenderTileCells,
            (world.DepthCells + TerrainGrid.RenderTileCells - 1) / TerrainGrid.RenderTileCells);

    private TerrainChunkCoord[] BuildDetailCoordinates(
        Vector3 cameraTarget,
        float cameraYaw,
        float cameraPitch,
        float cameraDistance,
        float aspectRatio,
        int centerTileX,
        int centerTileZ,
        int radiusTiles)
    {
        int tileCountX = (_world.WidthCells + TerrainGrid.RenderTileCells - 1) /
            TerrainGrid.RenderTileCells;
        int tileCountY = (_world.HeightCells + TerrainGrid.RenderTileCells - 1) /
            TerrainGrid.RenderTileCells;
        int tileCountZ = (_world.DepthCells + TerrainGrid.RenderTileCells - 1) /
            TerrainGrid.RenderTileCells;

        int minTileX = Math.Max(0, centerTileX - radiusTiles);
        int maxTileX = Math.Min(tileCountX - 1, centerTileX + radiusTiles);
        int minTileZ = Math.Max(0, centerTileZ - radiusTiles);
        int maxTileZ = Math.Min(tileCountZ - 1, centerTileZ + radiusTiles);
        int horizontalColumnCapacity = checked(
            (maxTileX - minTileX + 1) * (maxTileZ - minTileZ + 1));

        var priorities = new List<TerrainTilePriority>(horizontalColumnCapacity * 3);
        int selectedColumns = 0;
        int frustumRejected = 0;
        float spacing = TerrainGrid.SampleSpacingMeters;
        int haloSamples = Math.Max(TerrainGrid.AdaptiveHierarchyHaloSamples, TerrainGrid.MesherHalo);
        Vector3 cameraPosition = GetCameraPosition(
            cameraTarget, cameraYaw, cameraPitch, cameraDistance);

        // Frustum visibility is evaluated once per column. Final ordering is
        // distance-based, so repeatedly walking the same square rings is wasted work.
        for (int z = minTileZ; z <= maxTileZ; z++)
        for (int x = minTileX; x <= maxTileX; x++)
        {

            TerrainVerticalTileSelection selection = GetCachedVerticalTileSelection(x, z, tileCountY);
            ulong mask = selection.TileMask | _world.GetEditedVerticalTileMask(x, z);
            if (mask == 0UL)
                continue;

            selectedColumns++;
            int minSampleX = Math.Max(0, x * TerrainGrid.RenderTileCells - haloSamples);
            int maxSampleX = Math.Min(
                _world.WidthSamples - 1,
                (x + 1) * TerrainGrid.RenderTileCells + haloSamples);
            int minSampleZ = Math.Max(0, z * TerrainGrid.RenderTileCells - haloSamples);
            int maxSampleZ = Math.Min(
                _world.DepthSamples - 1,
                (z + 1) * TerrainGrid.RenderTileCells + haloSamples);

            if (tileCountY <= 64)
            {
                // Visit only vertical layers present in the column mask.
                // This avoids a full Y scan before distance sorting.
                mask &= TerrainVerticalTileMask.Full(tileCountY);
                while (mask != 0UL)
                {
                    int y = BitOperations.TrailingZeroCount(mask);
                    mask &= mask - 1UL;

                    if (!TryAddTilePriority(
                            _world, priorities, x, y, z,
                            minSampleX, maxSampleX, minSampleZ, maxSampleZ,
                            cameraPosition, cameraTarget,
                            cameraYaw, cameraPitch, cameraDistance, aspectRatio,
                            spacing, haloSamples))
                        frustumRejected++;
                }
            }
            else
            {
                // The 64-bit mask cannot represent taller worlds.
                for (int y = 0; y < tileCountY; y++)
                {
                    if (!TryAddTilePriority(
                            _world, priorities, x, y, z,
                            minSampleX, maxSampleX, minSampleZ, maxSampleZ,
                            cameraPosition, cameraTarget,
                            cameraYaw, cameraPitch, cameraDistance, aspectRatio,
                            spacing, haloSamples))
                        frustumRejected++;
                }
            }
        }

        priorities.Sort(static (a, b) =>
        {
            // Frustum is a scheduling hint, never a visibility gate.
            // Keep every candidate tile in the full-world set; frustum only changes build order.
            int comparison = b.FrustumVisible.CompareTo(a.FrustumVisible);
            if (comparison != 0)
                return comparison;

            comparison = a.DistanceSquared.CompareTo(b.DistanceSquared);
            if (comparison != 0)
                return comparison;

            comparison = a.Coordinate.X.CompareTo(b.Coordinate.X);
            if (comparison != 0)
                return comparison;
            comparison = a.Coordinate.Y.CompareTo(b.Coordinate.Y);
            return comparison != 0
                ? comparison
                : a.Coordinate.Z.CompareTo(b.Coordinate.Z);
        });

        var coordinates = new TerrainChunkCoord[priorities.Count];
        for (int i = 0; i < priorities.Count; i++)
            coordinates[i] = priorities[i].Coordinate;

        TerrainDiagnostics.Meshing(
            $"VERTICAL_SELECTION columns={selectedColumns} candidates={priorities.Count} " +
            $"frustumPreferred={priorities.Count - frustumRejected} prefetchOutsideFrustum={frustumRejected} " +
            $"windowColumns={horizontalColumnCapacity} " +
            $"maskCache={_verticalSelectionCache.Count}/{VerticalSelectionCacheCapacity} " +
            $"priority=frustum-then-distance-prefetch-included");

        return coordinates;
    }

    internal static bool TryAddTilePriority(
        TerrainWorldData world,
        List<TerrainTilePriority> priorities,
        int tileX,
        int tileY,
        int tileZ,
        int minSampleX,
        int maxSampleX,
        int minSampleZ,
        int maxSampleZ,
        Vector3 cameraPosition,
        Vector3 cameraTarget,
        float cameraYaw,
        float cameraPitch,
        float cameraDistance,
        float aspectRatio,
        float spacing,
        int haloSamples)
    {
        int minSampleY = Math.Max(0, tileY * TerrainGrid.RenderTileCells - haloSamples);
        int maxSampleY = Math.Min(
            world.HeightSamples - 1,
            (tileY + 1) * TerrainGrid.RenderTileCells + haloSamples);
        Vector3 boundsMin = world.OriginMeters + new Vector3(
            minSampleX * spacing, minSampleY * spacing, minSampleZ * spacing);
        Vector3 boundsMax = world.OriginMeters + new Vector3(
            maxSampleX * spacing, maxSampleY * spacing, maxSampleZ * spacing);

        bool frustumVisible = IntersectsCameraFrustum(
            boundsMin, boundsMax, cameraTarget,
            cameraYaw, cameraPitch, cameraDistance, aspectRatio);

        Vector3 tileCenter = (boundsMin + boundsMax) * 0.5f;
        priorities.Add(new TerrainTilePriority(
            frustumVisible,
            Vector3.DistanceSquared(cameraPosition, tileCenter),
            new TerrainChunkCoord(tileX, tileY, tileZ)));

        // False means "prefetch after visible tiles", not "discard this tile".
        return frustumVisible;
    }

    internal static Vector3 GetCameraPosition(
        Vector3 cameraTarget,
        float yaw,
        float pitch,
        float cameraDistance)
    {
        float sinYaw = MathF.Sin(yaw);
        float cosYaw = MathF.Cos(yaw);
        float sinPitch = MathF.Sin(pitch);
        float cosPitch = MathF.Cos(pitch);

        return cameraTarget + new Vector3(
            -sinYaw * cosPitch,
            sinPitch,
            cosYaw * cosPitch) * cameraDistance;
    }

    internal static bool IntersectsCameraFrustum(
        Vector3 boundsMin,
        Vector3 boundsMax,
        Vector3 cameraTarget,
        float yaw,
        float pitch,
        float cameraDistance,
        float aspectRatio)
    {
        TerrainCameraFrustum frustum = TerrainCameraFrustum.Create(
            cameraTarget, yaw, pitch, cameraDistance, aspectRatio);
        return frustum.IsValid && frustum.Intersects(boundsMin, boundsMax);
    }

    private TerrainVerticalTileSelection GetCachedVerticalTileSelection(
        int tileX,
        int tileZ,
        int tileCountY)
    {
        TerrainChunkColumnCoord key = new(tileX, tileZ);
        if (_verticalSelectionCache.TryGetValue(
                key, out TerrainVerticalTileSelection cached))
            return cached;

        TerrainVerticalTileSelection selection =
            _world.GetProceduralVerticalTileSelection(tileX, tileZ, tileCountY);

        if (_verticalSelectionCache.Count >= VerticalSelectionCacheCapacity &&
            _verticalSelectionCacheOrder.TryDequeue(out TerrainChunkColumnCoord oldest))
            _verticalSelectionCache.Remove(oldest);

        _verticalSelectionCache.Add(key, selection);
        _verticalSelectionCacheOrder.Enqueue(key);
        return selection;
    }

    private static Task BuildDetailBatchAsync(
        TerrainChunkCoord[] coordinates,
        long[] generations,
        TerrainTileSnapshot[] snapshots,
        double[] captureTimesMs,
        TerrainWorldData world,
        TerrainSourceHierarchy.SharedNodeCache adaptiveHierarchyCache,
        TerrainBaseDensityCacheStatistics cacheBefore,
        ConcurrentQueue<TerrainTileBuildResult> completedTiles)
    {
        return Task.Run(() =>
        {
            long started = Stopwatch.GetTimestamp();
            var meshTimesMs = new double[coordinates.Length];
            var triangleCounts = new int[coordinates.Length];
            var generatedNodes = new int[coordinates.Length];
            var leafCounts = new int[coordinates.Length];
            var hierarchyTimesMs = new double[coordinates.Length];
            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(
                    Environment.ProcessorCount - 1, 1, MaxConcurrentTileBuilds)
            };

            Parallel.For(0, coordinates.Length, options, i =>
            {
                TerrainTileSnapshot snapshot = snapshots[i];
                long meshStarted = Stopwatch.GetTimestamp();
                TerrainSurfacePacket? packet = BuildAdaptiveTile(
                    snapshot,
                    coordinates[i],
                    adaptiveHierarchyCache,
                    out TerrainHierarchyStatistics hierarchyStatistics,
                    out double hierarchyMs);
                hierarchyTimesMs[i] = hierarchyMs;
                meshTimesMs[i] = Stopwatch.GetElapsedTime(meshStarted).TotalMilliseconds;
                generatedNodes[i] = hierarchyStatistics.GeneratedNodes;
                leafCounts[i] = hierarchyStatistics.LeafNodes;
                triangleCounts[i] = packet?.TriangleCount ?? 0;

                completedTiles.Enqueue(new TerrainTileBuildResult(
                    coordinates[i], generations[i], snapshot.Version, packet));

                if (meshTimesMs[i] >= 1d)
                {
                    TerrainDiagnostics.Meshing(
                        $"ADAPTIVE_TILE_TIMING tile={coordinates[i]} capture={captureTimesMs[i]:0.###}ms " +
                        $"hierarchy={hierarchyTimesMs[i]:0.###}ms mesh={meshTimesMs[i]:0.###}ms " +
                        $"nodes={generatedNodes[i]} leaves={leafCounts[i]} " +
                        $"triangles={triangleCounts[i]} sourceVersion={snapshot.Version}");
                }

                snapshots[i] = null!;
            });

            int packetCount = 0;
            long triangleCount = 0;
            double totalMeshMs = 0d;
            double totalHierarchyMs = 0d;
            long totalNodes = 0;
            long totalLeaves = 0;
            double maxTileMs = 0d;
            for (int i = 0; i < triangleCounts.Length; i++)
            {
                if (triangleCounts[i] > 0)
                    packetCount++;
                triangleCount += triangleCounts[i];
                totalMeshMs += meshTimesMs[i];
                totalHierarchyMs += hierarchyTimesMs[i];
                totalNodes += generatedNodes[i];
                totalLeaves += leafCounts[i];
                maxTileMs = Math.Max(maxTileMs, captureTimesMs[i] + meshTimesMs[i]);
            }

            TerrainBaseDensityCacheStatistics cacheAfter = world.BaseDensityCacheStatistics;
            TerrainDiagnostics.Meshing(
                $"UNIFORM_BATCH_CACHE pages={cacheAfter.Pages}/{cacheAfter.Capacity} " +
                $"misses=+{cacheAfter.Misses - cacheBefore.Misses} " +
                $"evictions=+{cacheAfter.Evictions - cacheBefore.Evictions} " +
                $"sampleHits=+{cacheAfter.SampleHits - cacheBefore.SampleHits} " +
                $"samplesComputed=+{cacheAfter.SamplesComputed - cacheBefore.SamplesComputed} " +
                $"bytes={cacheAfter.Bytes}");

            TerrainDiagnostics.Meshing(
                $"ADAPTIVE_BATCH_BUILD_READY tiles={coordinates.Length} workers={options.MaxDegreeOfParallelism} " +
                $"packets={packetCount} triangles={triangleCount} nodes={totalNodes} leaves={totalLeaves} " +
                $"sharedCache={adaptiveHierarchyCache.Count} cacheHits={adaptiveHierarchyCache.Hits} " +
                $"cacheMisses={adaptiveHierarchyCache.Misses} hierarchy={totalHierarchyMs:0.###}ms " +
                $"capture={captureTimesMs.Sum():0.###}ms mesh={totalMeshMs:0.###}ms " +
                $"maxTile={maxTileMs:0.###}ms wall={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}ms");
        });
    }

    private static TerrainSurfacePacket? BuildAdaptiveTile(
        TerrainTileSnapshot snapshot,
        TerrainChunkCoord coordinate,
        TerrainSourceHierarchy.SharedNodeCache sharedNodeCache,
        out TerrainHierarchyStatistics statistics,
        out double hierarchyMilliseconds)
    {
        TerrainSampleBounds core = TerrainAdaptiveChunkMesher.GetCoreBounds(
            snapshot, coordinate);
        TerrainSampleBounds query = core.Expand(
            Math.Max(1, TerrainGrid.AdaptiveHierarchyHaloSamples));

        long started = Stopwatch.GetTimestamp();
        TerrainHierarchyBuildResult hierarchy = TerrainSourceHierarchy.Build(
            snapshot,
            query,
            maxNodeCount: 32_768,
            minimumLevel: TerrainGrid.AdaptiveMinimumLevel,
            maximumInterpolationErrorMeters: 0.35f,
            forceFineTileBounds: core,
            sharedNodeCache: sharedNodeCache);
        hierarchyMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        statistics = hierarchy.Statistics;
        return TerrainAdaptiveChunkMesher.Build(snapshot, hierarchy, coordinate);
    }

    internal static TerrainSurfacePacket? BuildUniformTile(
        TerrainTileSnapshot snapshot,
        TerrainChunkCoord coordinate) =>
        TerrainChunkMesher.Build(snapshot, coordinate);

    internal readonly record struct TerrainTilePriority(
        bool FrustumVisible,
        float DistanceSquared,
        TerrainChunkCoord Coordinate);

    private readonly record struct TerrainTileBuildResult(
        TerrainChunkCoord Coordinate,
        long Generation,
        long SourceVersion,
        TerrainSurfacePacket? Packet);

    private sealed class TerrainCaptureBatch(
        TerrainChunkCoord[] coordinates,
        long[] generations,
        TerrainTileSnapshot[] snapshots,
        double[] captureTimesMs,
        TerrainBaseDensityCacheStatistics cacheBefore,
        long worldVersion,
        int startCoordinateIndex)
    {
        public int StartCoordinateIndex { get; } = startCoordinateIndex;
        public TerrainChunkCoord[] Coordinates { get; } = coordinates;
        public long[] Generations { get; } = generations;
        public TerrainTileSnapshot[] Snapshots { get; } = snapshots;
        public double[] CaptureTimesMs { get; } = captureTimesMs;
        public TerrainBaseDensityCacheStatistics CacheBefore { get; } = cacheBefore;
        public long WorldVersion { get; } = worldVersion;
        public long StartedAt { get; } = Stopwatch.GetTimestamp();
        public int NextIndex;
        public int CaptureFrames;
        public int NextProgressLogAt = 16_384;
        public double CaptureWorkMs;
    }

}
