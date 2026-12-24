using System.Diagnostics;
using System.Threading.Channels;

using RimClone.Engine.Diagnostics;
using RimClone.Engine.Graphics;

namespace RimClone.Engine.Terrain;

internal readonly record struct TerrainLodBuildRequest(
    long SelectionRevision,
    long SourceVersion,
    TerrainLodDrawCommand Command,
    TerrainTileSnapshot? Snapshot,
    ulong SourceFingerprint,
    int ChunkCells,
    long EnqueuedTimestamp);

internal readonly record struct TerrainLodBuildResult(
    long SelectionRevision,
    long SourceVersion,
    TerrainLodDrawCommand Command,
    TerrainLodMeshPacket? Packet,
    Exception? Error,
    bool Skipped = false,
    bool NeedsSnapshot = false,
    bool FromBake = false);

/// <summary>
/// Bounded worker pool for whole LOD nodes. Completed meshes are baked to disk;
/// a cache hit bypasses SDF sampling, Transvoxel extraction and mesh optimization.
/// </summary>
internal sealed class TerrainLodMeshWorkerPool : IAsyncDisposable
{
    private readonly Channel<TerrainLodBuildRequest> _requests;
    private readonly Channel<TerrainLodBuildResult> _completed;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task[] _workers;
    private readonly int _chunkCells;
    private readonly int _queueCapacity;
    private readonly TerrainLodBakeStore _bakeStore;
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
        ulong worldBakeFingerprint = 0)
    {
        if (workerCount < 1 || workerCount > 16)
            throw new ArgumentOutOfRangeException(nameof(workerCount));
        if (queueCapacity < workerCount)
            throw new ArgumentOutOfRangeException(nameof(queueCapacity));
        if (chunkCells is < 4 or > 32 || (chunkCells & (chunkCells - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(chunkCells));

        _chunkCells = chunkCells;
        _queueCapacity = queueCapacity;
        _bakeStore = new TerrainLodBakeStore(worldBakeFingerprint, chunkCells);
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

    public bool HasBake(
        in TerrainLodDrawCommand command,
        ulong sourceFingerprint) =>
        // GPU meshing needs a fresh immutable source snapshot. The worker only
        // reads a baked CPU mesh when GPU meshing is disabled, so do not let a
        // matching disk entry suppress snapshot capture in the GPU path.
        !TerrainGpuSourceSampleBlock.MeshEnabled &&
        _bakeStore.Contains(command, sourceFingerprint);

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
        long sourceVersion,
        TerrainLodDrawCommand command,
        TerrainTileSnapshot? snapshot,
        ulong sourceFingerprint)
    {
        long enqueuedTimestamp = TerrainDiagnostics.BeginStage();
        Interlocked.Increment(ref _pendingRequests);
        if (_requests.Writer.TryWrite(new TerrainLodBuildRequest(
                selectionRevision,
                sourceVersion,
                command,
                snapshot,
                sourceFingerprint,
                _chunkCells,
                enqueuedTimestamp)))
            return true;

        Interlocked.Decrement(ref _pendingRequests);
        return false;
    }

    public bool TryDequeue(out TerrainLodBuildResult result) =>
        _completed.Reader.TryRead(out result);

    public void Complete() => _requests.Writer.TryComplete();

    private async Task WorkerLoopAsync()
    {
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
                    request.SourceVersion != active.SourceVersion ||
                    !active.Commands.Contains(request.Command))
                {
                    await _completed.Writer.WriteAsync(
                        new TerrainLodBuildResult(
                            request.SelectionRevision,
                            request.SourceVersion,
                            request.Command,
                            null,
                            null,
                            Skipped: true),
                        _shutdown.Token).ConfigureAwait(false);
                    continue;
                }

                TerrainLodMeshPacket? packet = null;
                Exception? error = null;
                bool needsSnapshot = false;
                bool fromBake = false;

                int diagnosticId = Interlocked.Increment(ref _diagnosticBuildSequence);
                bool traceBuild = diagnosticId <= 8;
                if (traceBuild)
                {
                    TerrainLodNodeKey node = request.Command.Node;
                    TerrainDiagnostics.Checkpoint(
                        $"LOD_WORKER_BUILD_BEGIN id={diagnosticId} thread={Environment.CurrentManagedThreadId} " +
                        $"version={request.SourceVersion} node={node.Lod}:{node.X},{node.Y},{node.Z} " +
                        $"mask={request.Command.TransitionMask}");
                }

                double bakeReadMs = 0d;
                double meshBuildMs = 0d;
                double gpuPrepareMs = 0d;
                long workerBuildStarted = TerrainDiagnostics.BeginStage();
                try
                {
                    long bakeReadStarted = Stopwatch.GetTimestamp();
                    fromBake = !TerrainGpuSourceSampleBlock.MeshEnabled &&
                        _bakeStore.TryLoad(
                            request.Command,
                            request.SourceFingerprint,
                            request.SourceVersion,
                            out packet);
                    bakeReadMs = Stopwatch.GetElapsedTime(bakeReadStarted).TotalMilliseconds;

                    if (!fromBake && request.Snapshot is null)
                    {
                        // The bake disappeared or was corrupt after the render-thread
                        // existence check. Ask for a source capture and retry without
                        // blocking this worker on world-owned data.
                        needsSnapshot = true;
                    }
                    else if (!fromBake)
                    {
                        long meshStarted = Stopwatch.GetTimestamp();
                        packet = mesher.Build(
                            request.Snapshot!,
                            request.Command,
                            request.ChunkCells);
                        meshBuildMs = Stopwatch.GetElapsedTime(meshStarted).TotalMilliseconds;

                        if (packet is TerrainLodMeshPacket built &&
                            built.GpuSourceSamples is not null &&
                            built.TriangleCount == 0)
                        {
                            // GPU-owned regular and transition extraction produces no
                            // CPU vertex/index payload. Pass the source page directly
                            // to the renderer; do not run meshoptimizer for empty data.
                            packet = built;
                        }
                        else if (packet is TerrainLodMeshPacket cpuBuilt &&
                                 cpuBuilt.TriangleCount > 0)
                        {
                            long prepareStarted = Stopwatch.GetTimestamp();
                            TerrainChunkCoord rendererKey =
                                TerrainLodPacketAdapter.GetRendererKey(cpuBuilt);
                            TerrainSurfacePacket surface =
                                TerrainLodPacketAdapter.ToSurfacePacket(cpuBuilt, rendererKey);
                            long optimizationStarted = TerrainDiagnostics.BeginStage();
                            TerrainGpuMeshData prepared = TerrainGpuMeshAdapter.Build(surface);
                            TerrainDiagnostics.RecordStage(
                                TerrainProfileStage.MeshOptimization,
                                optimizationStarted);
                            packet = cpuBuilt with { PreparedGpuMesh = prepared };
                            gpuPrepareMs = Stopwatch.GetElapsedTime(prepareStarted).TotalMilliseconds;
                        }
                        else
                        {
                            packet = null;
                        }

                        // Empty nodes are persisted too, preventing repeated SDF scans
                        // of the same air-only volumes on later visits.
                        if (!TerrainGpuSourceSampleBlock.MeshEnabled)
                        {
                            _bakeStore.QueueSave(
                                request.Command,
                                request.SourceFingerprint,
                                packet);
                        }
                    }

                    if (traceBuild)
                    {
                        TerrainDiagnostics.Checkpoint(
                            $"LOD_WORKER_BUILD_END id={diagnosticId} " +
                            $"source={(fromBake ? "bake" : needsSnapshot ? "recapture" : "sdf")} " +
                            $"packet={(packet is null ? "empty" : "surface")} " +
                            $"triangles={packet?.TriangleCount ?? 0} " +
                            $"meshlets={packet?.PreparedGpuMesh?.MeshletCount ?? 0} " +
                            $"bakeRead={bakeReadMs:0.###}ms mesher={meshBuildMs:0.###}ms " +
                            $"gpuPrepare={gpuPrepareMs:0.###}ms");
                    }
                }
                catch (Exception exception)
                {
                    packet?.GpuSourceSamples?.Dispose();
                    packet = null;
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

                try
                {
                    await _completed.Writer.WriteAsync(
                        new TerrainLodBuildResult(
                            request.SelectionRevision,
                            request.SourceVersion,
                            request.Command,
                            packet,
                            error,
                            NeedsSnapshot: needsSnapshot,
                            FromBake: fromBake),
                        _shutdown.Token).ConfigureAwait(false);
                }
                catch
                {
                    packet?.GpuSourceSamples?.Dispose();
                    throw;
                }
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
            await _bakeStore.DisposeAsync().ConfigureAwait(false);
        }
    }
}
