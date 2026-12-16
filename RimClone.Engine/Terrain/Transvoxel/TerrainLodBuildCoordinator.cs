using System.Numerics;

namespace RimClone.Engine.Terrain;

/// <summary>
/// Main-thread coordinator for camera selection and immutable snapshot capture.
/// It schedules bounded batches into persistent workers and only forwards packets
/// that remain in the desired node set and still match the source revision.
/// </summary>
internal sealed class TerrainLodBuildCoordinator : IAsyncDisposable
{
    private readonly TerrainLodSelector _selector;
    private readonly TerrainLodMeshWorkerPool _workers;
    private readonly int _chunkCells;
    private readonly Dictionary<TerrainLodDrawCommand, TerrainLodMeshPacket?> _packetCache = new();
    private readonly List<TerrainLodDrawCommand> _staleCacheKeys = new(256);
    private readonly Queue<TerrainLodDrawCommand> _retryQueue = new();
    private readonly HashSet<TerrainLodDrawCommand> _retrySet = new();
    private readonly Dictionary<TerrainLodDrawCommand, int> _retryAttempts = new();
    private HashSet<TerrainLodDrawCommand> _desiredSet = new();
    private TerrainLodDrawCommand[] _commands = [];
    private int _nextCommand;
    private long _selectionRevision;
    private long _selectedSourceVersion = -1;
    private TerrainLodCamera _lastCamera;
    private bool _hasCamera;

    public TerrainLodSelectionStatistics Statistics { get; private set; }
    public long SelectionRevision => _selectionRevision;
    public int DesiredChunkCount => _commands.Length;
    public int PendingCaptureCount => Math.Max(0, _commands.Length - _nextCommand) + _retryQueue.Count;
    public int QueuedRequestCount => _workers.PendingCount;
    public Exception? LastBuildError { get; private set; }

    public TerrainLodBuildCoordinator(
        int chunkCells = 32,
        int maximumLod = 3,
        int workerCount = 4,
        int queueCapacity = 128)
    {
        _chunkCells = chunkCells;
        _selector = new TerrainLodSelector(chunkCells, maximumLod);
        _workers = new TerrainLodMeshWorkerPool(workerCount, queueCapacity, chunkCells);
    }

    /// <summary>
    /// Recomputes the full-world leaf set. Returns true when either camera LOD or
    /// source revision changed and a new generation of missing packets is required.
    /// </summary>
    public bool UpdateSelection(
        TerrainWorldData world,
        in TerrainLodCamera camera,
        Func<TerrainSampleBounds, int>? maximumAllowedLod = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        long sourceVersion = world.Version;
        if (sourceVersion == _selectedSourceVersion && _hasCamera && !CameraMovedEnough(camera))
            return false;

        TerrainLodSelectionResult result = _selector.Select(
            world, camera, maximumAllowedLod);

        bool sameSelection =
            sourceVersion == _selectedSourceVersion &&
            result.Chunks.Length == _desiredSet.Count;

        if (sameSelection)
        {
            foreach (TerrainLodDrawCommand command in result.Chunks)
            {
                if (!_desiredSet.Contains(command))
                {
                    sameSelection = false;
                    break;
                }
            }
        }

        Statistics = result.Statistics;
        _lastCamera = camera;
        _hasCamera = true;
        if (sameSelection)
            return false;

        bool sourceChanged = sourceVersion != _selectedSourceVersion;
        _selectionRevision++;
        _selectedSourceVersion = sourceVersion;
        LastBuildError = null;

        if (sourceChanged)
        {
            _packetCache.Clear();
            _retryQueue.Clear();
            _retrySet.Clear();
            _retryAttempts.Clear();
        }

        _commands = result.Chunks;
        _nextCommand = 0;
        _desiredSet = new HashSet<TerrainLodDrawCommand>(_commands);

        // Retain CPU packets for nodes that remain in the new desired set.
        // Old topology variants are dropped so the cache cannot grow across the world.
        _staleCacheKeys.Clear();
        foreach (TerrainLodDrawCommand cached in _packetCache.Keys)
            if (!_desiredSet.Contains(cached))
                _staleCacheKeys.Add(cached);
        foreach (TerrainLodDrawCommand stale in _staleCacheKeys)
            _packetCache.Remove(stale);

        _retryQueue.Clear();
        _retrySet.Clear();
        foreach (TerrainLodDrawCommand retry in _retryAttempts.Keys)
            if (!_desiredSet.Contains(retry))
                _staleCacheKeys.Add(retry);
        foreach (TerrainLodDrawCommand stale in _staleCacheKeys)
            _retryAttempts.Remove(stale);
        _staleCacheKeys.Clear();

        _workers.SetActiveGeneration(sourceVersion, _desiredSet);

        return true;
    }

    private bool CameraMovedEnough(in TerrainLodCamera camera)
    {
        const float PositionThresholdMeters = 0.5f;
        const float ProjectionThreshold = 1e-4f;

        return Vector3.DistanceSquared(camera.Position, _lastCamera.Position) >=
                   PositionThresholdMeters * PositionThresholdMeters ||
               camera.ViewportHeight != _lastCamera.ViewportHeight ||
               MathF.Abs(camera.VerticalFovRadians - _lastCamera.VerticalFovRadians) > ProjectionThreshold ||
               MathF.Abs(camera.TargetErrorPixels - _lastCamera.TargetErrorPixels) > ProjectionThreshold;
    }

    /// <summary>
    /// Captures and submits at most maxNodes immutable snapshots this frame.
    /// If the bounded queue is full, the next node remains pending for a later call.
    /// </summary>
    public int EnqueueSnapshotBatch(TerrainWorldData world, int maxNodes = 8)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (maxNodes <= 0 || world.Version != _selectedSourceVersion)
            return 0;

        int queued = 0;
        while (queued < maxNodes)
        {
            bool isRetry = _retryQueue.TryPeek(out TerrainLodDrawCommand retryCommand);
            if (!isRetry && _nextCommand >= _commands.Length)
                break;
            if (!_workers.CanAccept)
                break;

            TerrainLodDrawCommand command = isRetry
                ? retryCommand
                : _commands[_nextCommand];

            if (_packetCache.ContainsKey(command))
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
                continue;
            }

            TerrainTileSnapshot snapshot = world.CaptureLodChunk(command.Node, _chunkCells);
            if (!_workers.TryEnqueue(_selectionRevision, command, snapshot))
                break;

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
        }

        return queued;
    }

    /// <summary>
    /// Drains all currently completed items. A callback should upload/retain valid
    /// packets; no-longer-desired nodes and stale source revisions are silently discarded.
    /// </summary>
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
            if (result.SourceVersion != world.Version ||
                result.SourceVersion != _selectedSourceVersion ||
                !_desiredSet.Contains(result.Command))
                continue;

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
                _packetCache[result.Command] = null;
                continue;
            }

            _packetCache[result.Command] = packet;
            LastBuildError = null;
            accept(packet);
            accepted++;
        }

        return accepted;
    }

    public bool TryGetCachedPacket(
        TerrainLodDrawCommand command,
        out TerrainLodMeshPacket? packet) =>
        _packetCache.TryGetValue(command, out packet);

    public void VisitCachedPackets(Action<TerrainLodMeshPacket> visit)
    {
        ArgumentNullException.ThrowIfNull(visit);
        foreach (TerrainLodMeshPacket? packet in _packetCache.Values)
            if (packet is TerrainLodMeshPacket value)
                visit(value);
    }

    public ValueTask DisposeAsync() => _workers.DisposeAsync();
}
