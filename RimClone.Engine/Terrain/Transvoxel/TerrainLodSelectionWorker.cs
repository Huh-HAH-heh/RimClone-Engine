using System.Threading.Channels;

namespace RimClone.Engine.Terrain;

internal readonly record struct TerrainLodSelectionRequest(
    long Generation,
    int MaximumLod,
    TerrainLodSelectionSnapshot Source,
    TerrainLodCamera Camera,
    Func<TerrainSampleBounds, int>? MaximumAllowedLod,
    bool IsLocalUpdate = false,
    bool IsCameraIncremental = false,
    TerrainSampleBounds ChangedBounds = default,
    bool IsCoarseBootstrap = false);

internal readonly record struct TerrainLodSelectionWorkResult(
    long Generation,
    int MaximumLod,
    long SourceVersion,
    TerrainLodSelectionResult Selection,
    Exception? Error,
    bool IsLocalUpdate = false,
    bool IsCameraIncremental = false,
    TerrainSampleBounds ChangedBounds = default,
    bool IsCoarseBootstrap = false);

/// <summary>
/// Single-owner background selector. A one-item drop-oldest request channel
/// coalesces camera updates: the worker finishes its current traversal, then
/// processes only the newest queued camera. Rendering never waits for it.
/// </summary>
internal sealed class TerrainLodSelectionWorker : IAsyncDisposable
{
    private readonly Channel<TerrainLodSelectionRequest> _requests;
    private readonly Channel<TerrainLodSelectionWorkResult> _completed;
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _worker;
    private int _workerStarted;
    private readonly int _chunkCells;
    private long _runs;
    private long _lastElapsedTicks;

    public long Runs => Interlocked.Read(ref _runs);
    public double LastSelectionMilliseconds =>
        Interlocked.Read(ref _lastElapsedTicks) * 1000d / System.Diagnostics.Stopwatch.Frequency;

    public TerrainLodSelectionWorker(int chunkCells = 32)
    {
        _chunkCells = chunkCells;
        _requests = Channel.CreateBounded<TerrainLodSelectionRequest>(
            new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = true,
                AllowSynchronousContinuations = false
            });
        _completed = Channel.CreateBounded<TerrainLodSelectionWorkResult>(
            new BoundedChannelOptions(8)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = true,
                AllowSynchronousContinuations = false
            });

    }

    public bool TryRequest(in TerrainLodSelectionRequest request)
    {
        if (!_requests.Writer.TryWrite(request))
            return false;

        if (Interlocked.CompareExchange(ref _workerStarted, 1, 0) == 0)
            _worker = Task.Run(WorkerLoopAsync);

        return true;
    }

    public bool TryDequeue(out TerrainLodSelectionWorkResult result) =>
        _completed.Reader.TryRead(out result);

    private async Task WorkerLoopAsync()
    {
        var selector = new TerrainLodSelector(_chunkCells, 3);

        try
        {
            await foreach (TerrainLodSelectionRequest request in
                _requests.Reader.ReadAllAsync(_shutdown.Token).ConfigureAwait(false))
            {
                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    selector.SetMaximumLod(request.MaximumLod);
                    TerrainLodSelectionResult selection = request.IsCoarseBootstrap
                        ? selector.SelectCoarseBootstrap(request.Source, request.Camera)
                        : request.IsLocalUpdate
                            ? selector.SelectLocal(
                                request.Source,
                                request.Camera,
                                request.ChangedBounds,
                                request.MaximumAllowedLod)
                            : request.IsCameraIncremental
                                ? selector.SelectCameraIncremental(
                                    request.Source,
                                    request.Camera,
                                    request.MaximumAllowedLod)
                                : selector.Select(
                                    request.Source,
                                    request.Camera,
                                    request.MaximumAllowedLod);

                    _completed.Writer.TryWrite(new TerrainLodSelectionWorkResult(
                        request.Generation,
                        request.MaximumLod,
                        request.Source.Version,
                        selection,
                        null,
                        request.IsLocalUpdate,
                        request.IsCameraIncremental,
                        request.ChangedBounds,
                        request.IsCoarseBootstrap));
                }
                catch (Exception error)
                {
                    // A failed local traversal may have partially changed the selector's
                    // retained leaf set. Reset it so the next request falls back to a full select.
                    selector = new TerrainLodSelector(_chunkCells, request.MaximumLod);
                    _completed.Writer.TryWrite(new TerrainLodSelectionWorkResult(
                        request.Generation,
                        request.MaximumLod,
                        request.Source.Version,
                        default,
                        error,
                        request.IsLocalUpdate,
                        request.IsCameraIncremental,
                        request.ChangedBounds,
                        request.IsCoarseBootstrap));
                }
                finally
                {
                    Interlocked.Exchange(
                        ref _lastElapsedTicks,
                        System.Diagnostics.Stopwatch.GetTimestamp() - started);
                    Interlocked.Increment(ref _runs);
                }
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
        finally
        {
            _completed.Writer.TryComplete();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _requests.Writer.TryComplete();
        _shutdown.Cancel();
        try
        {
            if (_worker is Task worker)
                await worker.ConfigureAwait(false);
            else
                _completed.Writer.TryComplete();
        }
        finally
        {
            _shutdown.Dispose();
        }
    }
}
