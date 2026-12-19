using System.Threading.Channels;

using RimClone.Engine.Diagnostics;

namespace RimClone.Engine.Terrain;

internal readonly record struct TerrainLodBuildRequest(
    long SelectionRevision,
    TerrainLodDrawCommand Command,
    TerrainTileSnapshot Snapshot,
    int ChunkCells);

internal readonly record struct TerrainLodBuildResult(
    long SelectionRevision,
    long SourceVersion,
    TerrainLodDrawCommand Command,
    TerrainLodMeshPacket? Packet,
    Exception? Error,
    bool Skipped = false);

/// <summary>
/// Persistent worker pool for whole LOD nodes. The caller captures immutable source
/// snapshots on the world-owning thread, then submits one node per queue item.
/// Each worker owns and reuses its own mesher instance.
/// </summary>
internal sealed class TerrainLodMeshWorkerPool : IAsyncDisposable
{
    private readonly Channel<TerrainLodBuildRequest> _requests;
    private readonly Channel<TerrainLodBuildResult> _completed;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task[] _workers;
    private readonly int _chunkCells;
    private readonly int _queueCapacity;
    private readonly TerrainSourceHierarchy.SharedNodeCache _adaptiveHierarchyCache;
    private int _pendingRequests;
    private static int _diagnosticBuildSequence;
    private ActiveGeneration? _activeGeneration;

    private sealed record ActiveGeneration(
        long SourceVersion,
        HashSet<TerrainLodDrawCommand> Commands);

    public int WorkerCount => _workers.Length;
    public int PendingCount => Volatile.Read(ref _pendingRequests);
    public bool CanAccept => PendingCount < _queueCapacity;

    public TerrainLodMeshWorkerPool(
        int workerCount = 4,
        int queueCapacity = 128,
        int chunkCells = 32,
        TerrainSourceHierarchy.SharedNodeCache? adaptiveHierarchyCache = null)
    {
        if (workerCount < 1 || workerCount > 16)
            throw new ArgumentOutOfRangeException(nameof(workerCount));
        if (queueCapacity < workerCount)
            throw new ArgumentOutOfRangeException(nameof(queueCapacity));
        if (chunkCells is < 4 or > 32 || (chunkCells & (chunkCells - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(chunkCells));

        _chunkCells = chunkCells;
        _queueCapacity = queueCapacity;
        _adaptiveHierarchyCache = adaptiveHierarchyCache ?? new TerrainSourceHierarchy.SharedNodeCache();
        _requests = Channel.CreateBounded<TerrainLodBuildRequest>(
            new BoundedChannelOptions(queueCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleWriter = true,
                SingleReader = false,
                AllowSynchronousContinuations = false
            });
        _completed = Channel.CreateBounded<TerrainLodBuildResult>(
            new BoundedChannelOptions(queueCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleWriter = false,
                SingleReader = true,
                AllowSynchronousContinuations = false
            });

        _workers = new Task[workerCount];
        for (int i = 0; i < workerCount; i++)
            _workers[i] = Task.Run(WorkerLoopAsync);
    }

    public void SetActiveGeneration(
        long sourceVersion,
        HashSet<TerrainLodDrawCommand> activeCommands)
    {
        ArgumentNullException.ThrowIfNull(activeCommands);
        Volatile.Write(
            ref _activeGeneration,
            new ActiveGeneration(sourceVersion, activeCommands));
    }

    public bool TryEnqueue(
        long selectionRevision,
        TerrainLodDrawCommand command,
        TerrainTileSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Interlocked.Increment(ref _pendingRequests);
        if (_requests.Writer.TryWrite(new TerrainLodBuildRequest(
                selectionRevision,
                command,
                snapshot,
                _chunkCells)))
            return true;

        Interlocked.Decrement(ref _pendingRequests);
        return false;
    }

    public bool TryDequeue(out TerrainLodBuildResult result) =>
        _completed.Reader.TryRead(out result);

    public void Complete() => _requests.Writer.TryComplete();

    private async Task WorkerLoopAsync()
    {
        var mesher = new TerrainLodAdaptiveMesher(_adaptiveHierarchyCache);

        try
        {
            await foreach (TerrainLodBuildRequest request in
                _requests.Reader.ReadAllAsync(_shutdown.Token).ConfigureAwait(false))
            {
                Interlocked.Decrement(ref _pendingRequests);
                ActiveGeneration? active = Volatile.Read(ref _activeGeneration);
                if (active is null ||
                    request.Snapshot.Version != active.SourceVersion ||
                    !active.Commands.Contains(request.Command))
                {
                    // Return a lightweight completion so the coordinator can release
                    // this in-flight key and reschedule it if a later selection needs it.
                    await _completed.Writer.WriteAsync(
                        new TerrainLodBuildResult(
                            request.SelectionRevision,
                            request.Snapshot.Version,
                            request.Command,
                            null,
                            null,
                            Skipped: true),
                        _shutdown.Token).ConfigureAwait(false);
                    continue;
                }

                TerrainLodMeshPacket? packet = null;
                Exception? error = null;

                int diagnosticId = Interlocked.Increment(ref _diagnosticBuildSequence);
                bool traceBuild = diagnosticId <= 8;
                if (traceBuild)
                {
                    TerrainDiagnostics.Checkpoint(
                        $"LOD_WORKER_BUILD_BEGIN id={diagnosticId} thread={Environment.CurrentManagedThreadId} " +
                        $"version={request.Snapshot.Version} node={request.Command.Node} " +
                        $"mask={request.Command.TransitionMask}");
                }

                try
                {
                    packet = mesher.Build(
                        request.Snapshot,
                        request.Command,
                        request.ChunkCells);
                }
                catch (Exception exception)
                {
                    error = exception;
                    if (traceBuild)
                    {
                        TerrainDiagnostics.Checkpoint(
                            $"LOD_WORKER_BUILD_ERROR id={diagnosticId} type={exception.GetType().FullName} " +
                            $"message={exception.Message}");
                    }
                }

                if (traceBuild)
                {
                    TerrainDiagnostics.Checkpoint(
                        $"LOD_WORKER_BUILD_END id={diagnosticId} " +
                        $"packet={(packet is null ? "null" : "surface")} " +
                        $"triangles={packet?.TriangleCount ?? 0}");
                }

                await _completed.Writer.WriteAsync(
                    new TerrainLodBuildResult(
                        request.SelectionRevision,
                        request.Snapshot.Version,
                        request.Command,
                        packet,
                        error),
                    _shutdown.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        _requests.Writer.TryComplete();
        _shutdown.Cancel();
        try
        {
            await Task.WhenAll(_workers).ConfigureAwait(false);
        }
        finally
        {
            _completed.Writer.TryComplete();
            _shutdown.Dispose();
        }
    }
}
