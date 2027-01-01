using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;

using RimClone.Engine.Diagnostics;

namespace RimClone.Engine.Terrain;

/// <summary>
/// Owns the authoritative terrain source and serializes brush commits.
/// SparseBrick reads the source through immutable density snapshots; this class
/// does not build render meshes or run a camera-dependent LOD pipeline.
/// </summary>
internal sealed class TerrainWorldScene : IDisposable, IAsyncDisposable
{
    private const int RecentMarkerCapacity = 12;

    private readonly TerrainWorldData _world = TerrainWorldData.CreateDefault();
    private readonly LinkedList<TerrainPendingBrushEdit> _pendingBrushEdits = new();
    private readonly ConcurrentQueue<TerrainCommittedEdit> _committedEdits = new();
    private readonly List<TerrainEditMarker> _recentEditMarkers = new(RecentMarkerCapacity);

    private Task<TerrainBrushEditBuildResult>? _pendingBrushBuild;
    private TerrainPendingBrushEdit _activeBrushEdit;
    private long _nextBrushEditId;
    private long _editMarkerRevision;

    public TerrainWorldData WorldForRaycast => _world;
    public TerrainStorageStatistics StorageStatistics => _world.GetStorageStatistics();
    public TerrainBaseDensityCacheStatistics BaseDensityCacheStatistics =>
        _world.BaseDensityCacheStatistics;

    public bool CanEdit => true;
    public bool UseDetailedSurface => true;
    public bool IsBuildingDetail => false;
    public bool IsCapturingDetail => false;
    public bool IsBuildingOverview => false;
    public bool IsSynchronizingEdits =>
        _pendingBrushBuild is not null || _pendingBrushEdits.Count > 0;

    public float ActiveMeshStepMeters => TerrainGrid.SampleSpacingMeters;

    public long EditMarkerRevision => _editMarkerRevision;
    public int RecentEditMarkerCount => _recentEditMarkers.Count;
    public TerrainEditMarker[] CaptureRecentEditMarkers() => _recentEditMarkers.ToArray();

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

        long id = ++_nextBrushEditId;
        _pendingBrushEdits.AddLast(new TerrainPendingBrushEdit(id, brush, stroke));
        TerrainDiagnostics.Editor(
            $"SPARSE_EDIT_QUEUED id={id} brush={brush.Name} sourceVersion={_world.Version} " +
            $"bounds={changedBounds} queued={_pendingBrushEdits.Count + (_pendingBrushBuild is null ? 0 : 1)} " +
            $"elapsed={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}ms");
        return true;
    }

    /// <summary>
    /// Applies one brush operation on a worker against a copy-on-write fork.
    /// The live world is updated only on the frame thread after version validation.
    /// </summary>
    public void ProcessSparseEdits()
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
                TerrainDiagnostics.Editor(
                    $"BRUSH_EDIT_FAILED id={_activeBrushEdit.Id} " +
                    $"brush={_activeBrushEdit.Brush.Name} error={exception}");
                TerrainDiagnostics.Editor(
                    $"STROKE_REJECTED reason=worker-exception brush={_activeBrushEdit.Brush.Name} " +
                    $"hit={_activeBrushEdit.Stroke.Center} affectedBlocks=0");
            }

            if (hasResult)
            {
                if (result.ExpectedVersion != _world.Version)
                {
                    _pendingBrushEdits.AddFirst(_activeBrushEdit);
                    TerrainDiagnostics.Editor(
                        $"BRUSH_EDIT_REBASE id={_activeBrushEdit.Id} " +
                        $"expected={result.ExpectedVersion} actual={_world.Version}");
                }
                else if (result.ChangedBounds.IsEmpty)
                {
                    TerrainDiagnostics.Editor(
                        $"BRUSH_EDIT_NO_CHANGE id={result.Id} brush={_activeBrushEdit.Brush.Name}");
                    TerrainDiagnostics.Editor(
                        $"STROKE_REJECTED reason=no-sample-change brush={_activeBrushEdit.Brush.Name} " +
                        $"hit={_activeBrushEdit.Stroke.Center} affectedBlocks={result.AffectedBlockCount}");
                }
                else if (!_world.TryCommitEditFork(
                    result.Fork,
                    result.ChangedBounds,
                    result.ExpectedVersion,
                    out long committedVersion))
                {
                    _pendingBrushEdits.AddFirst(_activeBrushEdit);
                    TerrainDiagnostics.Editor(
                        $"BRUSH_EDIT_REBASE id={_activeBrushEdit.Id} " +
                        $"expected={result.ExpectedVersion} actual={_world.Version}");
                }
                else
                {
                    bool affectsGeometry = _activeBrushEdit.Brush is not PaintTerrainBrush;
                    _committedEdits.Enqueue(new TerrainCommittedEdit(
                        result.Id,
                        _activeBrushEdit.Brush.Name,
                        result.ChangedBounds,
                        committedVersion,
                        affectsGeometry,
                        _activeBrushEdit.Stroke.Center));

                    _recentEditMarkers.Add(new TerrainEditMarker(
                        _activeBrushEdit.Stroke.Center,
                        _activeBrushEdit.Stroke.RadiusMeters,
                        result.ChangedBounds,
                        _activeBrushEdit.Brush.Name,
                        committedVersion));
                    if (_recentEditMarkers.Count > RecentMarkerCapacity)
                        _recentEditMarkers.RemoveAt(0);

                    _editMarkerRevision++;
                    TerrainDiagnostics.Editor(
                        $"STROKE_APPLY brush={_activeBrushEdit.Brush.Name} " +
                        $"hit={_activeBrushEdit.Stroke.Center} affectedBlocks={result.AffectedBlockCount} " +
                        $"bounds={result.ChangedBounds} version={committedVersion}");
                    TerrainDiagnostics.Editor(
                        $"SPARSE_EDIT_COMMITTED id={result.Id} brush={_activeBrushEdit.Brush.Name} " +
                        $"affectedBlocks={result.AffectedBlockCount} " +
                        $"version={result.ExpectedVersion}->{committedVersion} " +
                        $"bounds={result.ChangedBounds}");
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
        _pendingBrushBuild = Task.Run(() =>
        {
            TerrainSampleBounds changedBounds = operation.Brush.Apply(fork, operation.Stroke);
            return new TerrainBrushEditBuildResult(
                operation.Id,
                expectedVersion,
                fork,
                changedBounds,
                fork.EditedStorageBlockCount);
        });
    }

    public bool TryDequeueCommittedEdit(out TerrainCommittedEdit edit)
    {
        if (_committedEdits.TryDequeue(out edit))
            return true;

        edit = default;
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        if (_pendingBrushBuild is null)
            return;

        try
        {
            await _pendingBrushBuild.ConfigureAwait(false);
        }
        catch
        {
            // The edit failure is reported by ProcessSparseEdits during normal operation.
        }
    }

    public void Dispose() =>
        DisposeAsync().AsTask().GetAwaiter().GetResult();
}

internal readonly record struct TerrainCommittedEdit(
    long Id,
    string BrushName,
    TerrainSampleBounds ChangedBounds,
    long SourceVersion,
    bool AffectsGeometry,
    Vector3 BrushCenter);
