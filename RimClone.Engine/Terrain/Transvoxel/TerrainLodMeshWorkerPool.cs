using System.Diagnostics;
using System.Threading.Channels;

using RimClone.Engine.Diagnostics;
using RimClone.Engine.Graphics;

namespace RimClone.Engine.Terrain;

internal readonly record struct TerrainLodBuildRequest(
    long SelectionRevision,
    TerrainLodDrawCommand Command,
    TerrainTileSnapshot Snapshot,
    int ChunkCells,
    long EnqueuedTimestamp);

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
    private int _workersStarted;
    private readonly int _chunkCells;
    private readonly int _queueCapacity;
    private int _pendingRequests;
    private static int _diagnosticBuildSequence;
    private ActiveGeneration? _activeGeneration;

    private sealed record ActiveGeneration(
        long SourceVersion,
        HashSet<TerrainLodDrawCommand> Commands);

    public int WorkerCount => Volatile.Read(ref _workersStarted) == 0 ? 0 : _workers.Length;
    public int PendingCount => Volatile.Read(ref _pendingRequests);
    public bool CanAccept => PendingCount < _queueCapacity;

    public TerrainLodMeshWorkerPool(
        int workerCount = 4,
        int queueCapacity = 128,
        int chunkCells = 32)
    {
        if (workerCount < 1 || workerCount > 16)
            throw new ArgumentOutOfRangeException(nameof(workerCount));
        if (queueCapacity < workerCount)
            throw new ArgumentOutOfRangeException(nameof(queueCapacity));
        if (chunkCells is < 4 or > 32 || (chunkCells & (chunkCells - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(chunkCells));

        _chunkCells = chunkCells;
        _queueCapacity = queueCapacity;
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
        long enqueuedTimestamp = TerrainDiagnostics.BeginStage();
        Interlocked.Increment(ref _pendingRequests);
        if (!_requests.Writer.TryWrite(new TerrainLodBuildRequest(
                selectionRevision,
                command,
                snapshot,
                _chunkCells,
                enqueuedTimestamp)))
        {
            Interlocked.Decrement(ref _pendingRequests);
            return false;
        }

        EnsureWorkersStarted();
        return true;
    }

    private void EnsureWorkersStarted()
    {
        if (Interlocked.CompareExchange(ref _workersStarted, 1, 0) != 0)
            return;

        for (int i = 0; i < _workers.Length; i++)
            _workers[i] = Task.Run(WorkerLoopAsync);
    }

    public bool TryDequeue(out TerrainLodBuildResult result) =>
        _completed.Reader.TryRead(out result);

    public void Complete() => _requests.Writer.TryComplete();

    private async Task WorkerLoopAsync()
    {
        // Keep camera LOD jobs on the established bounded Transvoxel path.
        // Adaptive source extraction remains in the full-world detail builder.
        var mesher = new TerrainLodTransvoxelMesher();

        try
        {
            await foreach (TerrainLodBuildRequest request in
                _requests.Reader.ReadAllAsync(_shutdown.Token).ConfigureAwait(false))
            {
                Interlocked.Decrement(ref _pendingRequests);
                TerrainDiagnostics.RecordStage(
                    TerrainProfileStage.WorkerQueueWait,
                    request.EnqueuedTimestamp);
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
                    TerrainLodNodeKey node = request.Command.Node;
                    TerrainDiagnostics.Checkpoint(
                        $"LOD_WORKER_BUILD_BEGIN id={diagnosticId} thread={Environment.CurrentManagedThreadId} " +
                        $"version={request.Snapshot.Version} node={node.Lod}:{node.X},{node.Y},{node.Z} " +
                        $"mask={request.Command.TransitionMask}");
                }

                double meshBuildMs = 0d;
                double gpuPrepareMs = 0d;
                long workerBuildStarted = TerrainDiagnostics.BeginStage();
                try
                {
                    long meshStarted = Stopwatch.GetTimestamp();
                    packet = mesher.Build(
                        request.Snapshot,
                        request.Command,
                        request.ChunkCells);
                    meshBuildMs = Stopwatch.GetElapsedTime(meshStarted).TotalMilliseconds;

                    // Meshoptimizer is CPU work. Run it beside meshing, not in the
                    // frame thread immediately before VMA buffer creation.
                    if (packet is TerrainLodMeshPacket built && built.TriangleCount > 0)
                    {
                        long prepareStarted = Stopwatch.GetTimestamp();
                        TerrainChunkCoord rendererKey =
                            TerrainLodPacketAdapter.GetRendererKey(built);
                        TerrainSurfacePacket surface =
                            TerrainLodPacketAdapter.ToSurfacePacket(built, rendererKey);
                        long optimizationStarted = TerrainDiagnostics.BeginStage();
                        TerrainGpuMeshData prepared = TerrainGpuMeshAdapter.Build(surface);
                        TerrainDiagnostics.RecordStage(
                            TerrainProfileStage.MeshOptimization,
                            optimizationStarted);
                        packet = built with { PreparedGpuMesh = prepared };
                        gpuPrepareMs = Stopwatch.GetElapsedTime(prepareStarted).TotalMilliseconds;
                    }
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

                TerrainDiagnostics.RecordStage(
                    TerrainProfileStage.WorkerBuild,
                    workerBuildStarted);

                if (traceBuild)
                {
                    TerrainDiagnostics.Checkpoint(
                        $"LOD_WORKER_BUILD_END id={diagnosticId} " +
                        $"packet={(packet is null ? "null" : "surface")} " +
                        $"triangles={packet?.TriangleCount ?? 0} " +
                        $"meshlets={packet?.PreparedGpuMesh?.MeshletCount ?? 0} " +
                        $"mesher={meshBuildMs:0.###}ms gpuPrepare={gpuPrepareMs:0.###}ms");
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
            if (Volatile.Read(ref _workersStarted) != 0)
                await Task.WhenAll(_workers).ConfigureAwait(false);
        }
        finally
        {
            _completed.Writer.TryComplete();
            _shutdown.Dispose();
        }
    }
}
