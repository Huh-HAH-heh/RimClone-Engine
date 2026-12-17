using System.Diagnostics;
using System.Numerics;

namespace RimClone.Engine.Terrain;

/// <summary>
/// Main-thread coordinator for camera selection and immutable snapshot capture.
/// It schedules bounded batches into persistent workers and only forwards packets
/// that remain in the desired node set and still match the source revision.
/// </summary>
internal readonly record struct TerrainLodCachedGeometry(
    bool HasSurface,
    ulong GeometryHash,
    TerrainChunkCoord RendererKey,
    int VertexCount,
    int TriangleCount);

internal sealed class TerrainLodBuildCoordinator : IAsyncDisposable
{
    private readonly TerrainLodSelector _selector;
    private readonly TerrainLodMeshWorkerPool _workers;
    private readonly int _chunkCells;
    private readonly Dictionary<TerrainLodDrawCommand, TerrainLodCachedGeometry> _packetCache = new();
    private readonly List<TerrainLodDrawCommand> _staleCacheKeys = new(256);
    private readonly Queue<TerrainLodDrawCommand> _retryQueue = new();
    private readonly HashSet<TerrainLodDrawCommand> _retrySet = new();
    private readonly Dictionary<TerrainLodDrawCommand, int> _retryAttempts = new();
    private readonly HashSet<(long SourceVersion, TerrainLodDrawCommand Command)> _inFlight = new();
    private HashSet<TerrainLodDrawCommand> _desiredSet = new();
    private TerrainLodDrawCommand[] _commands = [];
    private int _nextCommand;
    private long _selectionRevision;
    private long _selectedSourceVersion = -1;
    private TerrainLodCamera _lastCamera;
    private long _lastSelectionTimestamp;
    private bool _hasCamera;

    public TerrainLodSelectionStatistics Statistics { get; private set; }
    public long SelectionRevision => _selectionRevision;
    public int DesiredChunkCount => _commands.Length;
    public int MaximumLod => _selector.MaximumLod;
    public TerrainLodDrawCommand[] Commands => _commands;
    public bool IsReady
    {
        get
        {
            foreach (TerrainLodDrawCommand command in _commands)
                if (!_packetCache.ContainsKey(command))
                    return false;
            return true;
        }
    }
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
        _selector = new TerrainLodSelector(chunkCells, maximumLod);
        _workers = new TerrainLodMeshWorkerPool(workerCount, queueCapacity, chunkCells);
    }

    public void SetMaximumLod(int maximumLod)
    {
        if (MaximumLod == maximumLod)
            return;

        _selector.SetMaximumLod(maximumLod);
        _hasCamera = false;
        _selectedSourceVersion = -1;
    }

    /// <summary>
    /// Evicts only LOD nodes whose sampled volume can read the edited source bounds.
    /// Unaffected geometry remains cached and can participate in the next atomic coverage swap.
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

        foreach (TerrainLodDrawCommand command in _staleCacheKeys)
            _packetCache.Remove(command);

        foreach (TerrainLodDrawCommand command in _retryAttempts.Keys)
            if (Intersects(
                    command.Node.Bounds(_chunkCells).Expand(2 * command.Node.Step),
                    changedBounds))
                _staleCacheKeys.Add(command);

        foreach (TerrainLodDrawCommand command in _staleCacheKeys)
            _retryAttempts.Remove(command);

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
    /// Recomputes the full-world leaf set. Returns true when camera LOD or source
    /// revision changes and a new generation of missing packets is required.
    /// </summary>
    public bool UpdateSelection(
        TerrainWorldData world,
        in TerrainLodCamera camera,
        Func<TerrainSampleBounds, int>? maximumAllowedLod = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        long sourceVersion = world.Version;
        if (sourceVersion == _selectedSourceVersion && _hasCamera)
        {
            bool projectionChanged =
                camera.ViewportHeight != _lastCamera.ViewportHeight ||
                MathF.Abs(camera.VerticalFovRadians - _lastCamera.VerticalFovRadians) > 1e-4f ||
                MathF.Abs(camera.TargetErrorPixels - _lastCamera.TargetErrorPixels) > 1e-4f;

            if (!projectionChanged && !CameraMovedEnough(camera))
                return false;

            // A WASD frame can move the camera by ~1 m at the default 60 m/s.
            // Re-running a full-world octree selection for every such frame stalls
            // the render thread. Keep the previous valid cover while the camera moves
            // and cap camera-driven global reselection to four times per second.
            if (!projectionChanged && _lastSelectionTimestamp != 0 &&
                Stopwatch.GetElapsedTime(_lastSelectionTimestamp).TotalMilliseconds < 250d)
                return false;
        }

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
        _lastSelectionTimestamp = Stopwatch.GetTimestamp();
        _hasCamera = true;
        if (sameSelection)
            return false;

        bool sourceChanged = sourceVersion != _selectedSourceVersion;
        _selectionRevision++;
        _selectedSourceVersion = sourceVersion;
        LastBuildError = null;

        if (sourceChanged)
        {
            // Source versions are global, but edits are spatial. InvalidateBounds
            // evicts only intersecting nodes; all other immutable packets remain valid.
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
        // LOD nodes are at least 32 m wide at level 0. Sub-metre camera
        // movement cannot justify a global topology rebuild.
        const float PositionThresholdMeters = 8f;

        return Vector3.DistanceSquared(camera.Position, _lastCamera.Position) >=
               PositionThresholdMeters * PositionThresholdMeters;
    }

    /// <summary>
    /// Captures and submits at most maxNodes immutable snapshots this frame.
    /// If the bounded queue is full, the next node remains pending for a later call.
    /// </summary>
    public int EnqueueSnapshotBatch(
        TerrainWorldData world,
        int maxNodes = 16,
        double captureBudgetMs = 2.0d)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (maxNodes <= 0 || captureBudgetMs <= 0d ||
            world.Version != _selectedSourceVersion)
            return 0;

        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        int queued = 0;
        while (queued < maxNodes &&
               (queued == 0 ||
                System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds < captureBudgetMs))
        {
            bool isRetry = _retryQueue.TryPeek(out TerrainLodDrawCommand retryCommand);
            if (!isRetry && _nextCommand >= _commands.Length)
                break;
            if (!_workers.CanAccept)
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
                continue;
            }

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
            _inFlight.Remove((result.SourceVersion, result.Command));
            if (result.SourceVersion != world.Version ||
                result.SourceVersion != _selectedSourceVersion ||
                !_desiredSet.Contains(result.Command))
                continue;

            if (result.Skipped)
            {
                // The node became desired again before its stale completion was
                // drained. It was not meshed and must not be cached as empty.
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
                _packetCache[result.Command] = new TerrainLodCachedGeometry(
                    false, 0UL, default, 0, 0);
                continue;
            }

            TerrainChunkCoord rendererKey = TerrainLodPacketAdapter.GetRendererKey(
                packet, (int)(_selectionRevision & 0x3FFF));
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

    public ValueTask DisposeAsync() => _workers.DisposeAsync();
}
