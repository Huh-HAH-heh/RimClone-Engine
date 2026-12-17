using System.Diagnostics;
using System.Numerics;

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
    int TriangleCount);

internal sealed class TerrainLodBuildCoordinator : IAsyncDisposable
{
    private static readonly HashSet<TerrainLodDrawCommand> EmptyDesiredSet = new();
    private readonly TerrainLodSelectionWorker _selectionWorker;
    private readonly TerrainLodMeshWorkerPool _workers;
    private readonly int _chunkCells;
    private readonly Dictionary<TerrainLodDrawCommand, TerrainLodCachedGeometry> _packetCache = new();
    private readonly List<TerrainLodDrawCommand> _staleCacheKeys = new(256);
    private readonly Queue<TerrainLodDrawCommand[]> _pendingCachePrune = new();
    private readonly Queue<TerrainLodDrawCommand> _retryQueue = new();
    private readonly HashSet<TerrainLodDrawCommand> _retrySet = new();
    private readonly Dictionary<TerrainLodDrawCommand, int> _retryAttempts = new();
    private readonly HashSet<(long SourceVersion, TerrainLodDrawCommand Command)> _inFlight = new();
    private HashSet<TerrainLodDrawCommand> _desiredSet = new();
    private TerrainLodDrawCommand[] _commands = [];
    private int _nextCommand;
    private int _pendingCachePruneIndex;
    private int _missingPackets;
    private long _meshGenerationSourceVersion = -1;
    private ulong _selectionSignature;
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

    public TerrainLodSelectionStatistics Statistics { get; private set; }
    public long SelectionRevision => _selectionRevision;
    public long SelectionWorkerRuns => _selectionWorker.Runs;
    public double LastSelectionMilliseconds => _selectionWorker.LastSelectionMilliseconds;
    public int DesiredChunkCount => _commands.Length;
    public int MaximumLod => _maximumLod;
    public TerrainLodDrawCommand[] Commands => _commands;
    public bool IsReady =>
        _selectedSourceVersion >= 0 &&
        _selectedMaximumLod == _maximumLod &&
        _missingPackets == 0;
    public int PendingCaptureCount => Math.Max(0, _commands.Length - _nextCommand) + _retryQueue.Count;
    public int QueuedRequestCount => _workers.PendingCount;
    public int InFlightCount => _inFlight.Count;
    public int WorkerCount => _workers.WorkerCount;
    public Exception? LastBuildError { get; private set; }
    public string? LastBuildErrorMessage => LastBuildError?.Message;

    public TerrainLodBuildCoordinator(
        int chunkCells = 32,
        int maximumLod = 3,
        int workerCount = 4,
        int queueCapacity = 32)
    {
        _chunkCells = chunkCells;
        _maximumLod = Math.Clamp(maximumLod, 1, 3);
        _selectionWorker = new TerrainLodSelectionWorker(chunkCells);
        _workers = new TerrainLodMeshWorkerPool(workerCount, queueCapacity, chunkCells);
    }

    public void SetMaximumLod(int maximumLod)
    {
        if (maximumLod is < 1 or > 3)
            throw new ArgumentOutOfRangeException(nameof(maximumLod));
        if (_maximumLod == maximumLod)
            return;

        _maximumLod = maximumLod;
        // Keep the current GPU coverage visible, but stop stale mesh jobs from
        // starting while the replacement topology is selected in the background.
        _workers.SetActiveGeneration(_selectedSourceVersion, EmptyDesiredSet);
        _lastRequestedMaximumLod = -1;
    }

    /// <summary>
    /// Invalidates only cached nodes whose sampled volume overlaps an edited source
    /// region. Unaffected mesh results remain reusable across source revisions.
    /// </summary>
    public void InvalidateBounds(in TerrainSampleBounds changedBounds)
    {
        if (changedBounds.IsEmpty)
            return;

        _staleCacheKeys.Clear();
        foreach (TerrainLodDrawCommand command in _packetCache.Keys)
        {
            TerrainSampleBounds sampledBounds = command.Node
                .Bounds(_chunkCells)
                .Expand(2 * command.Node.Step);
            if (Intersects(sampledBounds, changedBounds))
                _staleCacheKeys.Add(command);
        }

        foreach (TerrainLodDrawCommand command in _retryAttempts.Keys)
            if (Intersects(
                    command.Node.Bounds(_chunkCells).Expand(2 * command.Node.Step),
                    changedBounds))
                _staleCacheKeys.Add(command);

        foreach (TerrainLodDrawCommand command in _staleCacheKeys)
        {
            if (_packetCache.Remove(command) && _desiredSet.Contains(command))
                _missingPackets++;
            _retryAttempts.Remove(command);
        }

        _retryQueue.Clear();
        _retrySet.Clear();
        _staleCacheKeys.Clear();
        _nextCommand = 0;
    }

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
        Func<TerrainSampleBounds, int>? maximumAllowedLod = null)
    {
        ArgumentNullException.ThrowIfNull(world);

        bool selectionChanged = DrainSelectionResults(world.Version);
        PruneStaleCache(256);

        long sourceVersion = world.Version;
        if (sourceVersion != _meshGenerationSourceVersion)
        {
            _meshGenerationSourceVersion = sourceVersion;
            _workers.SetActiveGeneration(sourceVersion, EmptyDesiredSet);
        }
        bool sourceChanged = sourceVersion != _lastRequestedSourceVersion;
        bool maximumChanged = _maximumLod != _lastRequestedMaximumLod;
        bool projectionChanged =
            !_hasRequestedCamera ||
            camera.ViewportHeight != _lastRequestedCamera.ViewportHeight ||
            MathF.Abs(camera.VerticalFovRadians - _lastRequestedCamera.VerticalFovRadians) > 1e-4f ||
            MathF.Abs(camera.TargetErrorPixels - _lastRequestedCamera.TargetErrorPixels) > 1e-4f;
        bool cameraMoved = !_hasRequestedCamera || CameraMovedEnough(camera);
        bool intervalElapsed = _lastRequestTimestamp == 0 ||
            Stopwatch.GetElapsedTime(_lastRequestTimestamp).TotalMilliseconds >= 250d;

        // Do not snapshot/copy edited storage every painting frame. All
        // invalidations are coalesced to the same bounded 4 Hz selection cadence;
        // a maximum-LOD or projection change remains immediately actionable.
        if (maximumChanged || projectionChanged ||
            (intervalElapsed && (sourceChanged || cameraMoved)))
        {
            TerrainLodSelectionSnapshot snapshot = world.CaptureLodSelectionSnapshot();
            long generation = ++_requestGeneration;
            var request = new TerrainLodSelectionRequest(
                generation,
                _maximumLod,
                snapshot,
                camera,
                maximumAllowedLod);

            if (_selectionWorker.TryRequest(request))
            {
                _lastRequestedCamera = camera;
                _lastRequestTimestamp = Stopwatch.GetTimestamp();
                _lastRequestedSourceVersion = sourceVersion;
                _lastRequestedMaximumLod = _maximumLod;
                _hasRequestedCamera = true;
            }
        }

        return selectionChanged;
    }

    private bool DrainSelectionResults(long currentSourceVersion)
    {
        bool changed = false;
        while (_selectionWorker.TryDequeue(out TerrainLodSelectionWorkResult result))
        {
            if (result.Generation <= _appliedGeneration ||
                result.SourceVersion != currentSourceVersion ||
                result.MaximumLod != _maximumLod)
                continue;

            _appliedGeneration = result.Generation;
            if (result.Error is not null)
            {
                LastBuildError = result.Error;
                continue;
            }

            changed |= ApplySelection(result.SourceVersion, result.MaximumLod, result.Selection);
        }

        return changed;
    }

    private bool ApplySelection(
        long sourceVersion,
        int maximumLod,
        in TerrainLodSelectionResult result)
    {
        bool sameSelection =
            sourceVersion == _selectedSourceVersion &&
            maximumLod == _selectedMaximumLod &&
            result.Chunks.Length == _desiredSet.Count &&
            result.Signature == _selectionSignature;

        Statistics = result.Statistics;
        if (sameSelection)
            return false;

        bool sourceChanged = sourceVersion != _selectedSourceVersion;
        _selectionRevision++;
        _selectedSourceVersion = sourceVersion;
        _selectedMaximumLod = maximumLod;
        LastBuildError = null;

        if (_commands.Length > 0)
            _pendingCachePrune.Enqueue(_commands);

        _commands = result.Chunks;
        _desiredSet = result.CommandSet ?? new HashSet<TerrainLodDrawCommand>(_commands);
        _nextCommand = 0;
        _missingPackets = _commands.Length;
        _selectionSignature = result.Signature;

        _retryQueue.Clear();
        _retrySet.Clear();
        if (sourceChanged)
            _retryAttempts.Clear();

        _workers.SetActiveGeneration(sourceVersion, _desiredSet);
        _meshGenerationSourceVersion = sourceVersion;
        return true;
    }

    private void PruneStaleCache(int maxCommands)
    {
        int processed = 0;
        while (processed < maxCommands && _pendingCachePrune.TryPeek(out TerrainLodDrawCommand[]? commands))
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

        while (processed < maxNodes &&
               (processed == 0 || Stopwatch.GetElapsedTime(started).TotalMilliseconds < captureBudgetMs))
        {
            bool isRetry = _retryQueue.TryPeek(out TerrainLodDrawCommand retryCommand);
            if (!isRetry && _nextCommand >= _commands.Length)
                break;

            TerrainLodDrawCommand command = isRetry
                ? retryCommand
                : _commands[_nextCommand];

            var inFlightKey = (world.Version, command);
            if (_inFlight.Contains(inFlightKey))
            {
                if (isRetry)
                {
                    _retryQueue.Dequeue();
                    _retrySet.Remove(command);
                }
                else
                {
                    _nextCommand++;
                }

                processed++;
                continue;
            }

            if (_packetCache.ContainsKey(command))
            {
                if (_missingPackets > 0)
                    _missingPackets--;

                if (isRetry)
                {
                    _retryQueue.Dequeue();
                    _retrySet.Remove(command);
                }
                else
                {
                    _nextCommand++;
                }

                processed++;
                continue;
            }

            if (!_workers.CanAccept)
                break;

            TerrainTileSnapshot snapshot = world.CaptureLodChunk(command.Node, _chunkCells);
            if (!_workers.TryEnqueue(_selectionRevision, command, snapshot))
                break;
            _inFlight.Add(inFlightKey);

            if (isRetry)
            {
                _retryQueue.Dequeue();
                _retrySet.Remove(command);
            }
            else
            {
                _nextCommand++;
            }

            queued++;
            processed++;
        }

        return queued;
    }

    public int DrainCompleted(
        TerrainWorldData world,
        Action<TerrainLodMeshPacket> accept,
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
            _inFlight.Remove((result.SourceVersion, result.Command));
            if (result.SourceVersion != world.Version ||
                result.SourceVersion != _selectedSourceVersion ||
                _selectedMaximumLod != _maximumLod ||
                !_desiredSet.Contains(result.Command))
                continue;

            if (result.Skipped)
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
            if (result.Packet is not TerrainLodMeshPacket packet)
            {
                if (!_packetCache.ContainsKey(result.Command) && _missingPackets > 0)
                    _missingPackets--;
                _packetCache[result.Command] = new TerrainLodCachedGeometry(
                    false, 0UL, default, 0, 0);
                continue;
            }

            TerrainChunkCoord rendererKey = TerrainLodPacketAdapter.GetRendererKey(
                packet, (int)(_selectionRevision & 0x3FFF));
            if (!_packetCache.ContainsKey(result.Command) && _missingPackets > 0)
                _missingPackets--;
            _packetCache[result.Command] = new TerrainLodCachedGeometry(
                true,
                packet.GeometryHash,
                rendererKey,
                packet.Positions.Length,
                packet.TriangleCount);
            LastBuildError = null;
            accept(packet);
            accepted++;
        }

        return accepted;
    }

    public bool TryGetCachedGeometry(
        TerrainLodDrawCommand command,
        out TerrainLodCachedGeometry geometry) =>
        _packetCache.TryGetValue(command, out geometry);

    public async ValueTask DisposeAsync()
    {
        await _selectionWorker.DisposeAsync().ConfigureAwait(false);
        await _workers.DisposeAsync().ConfigureAwait(false);
    }
}
