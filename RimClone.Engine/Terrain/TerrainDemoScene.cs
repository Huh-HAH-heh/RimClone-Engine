using System.Numerics;
using System.Threading;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainDemoScene
{
    private readonly TerrainWorldData _source = new(
        widthSamples: 65,
        heightSamples: 33,
        depthSamples: 65,
        originMeters: new Vector3(-6.4f, -2.0f, -6.4f));

    private static readonly TerrainChunkCoord[] InitialDemoTiles =
    [
        new(0, 0, 0),
        new(1, 0, 0),
        new(0, 0, 1),
        new(1, 0, 1)
    ];

    private readonly TerrainSurfaceCache _surfaceCache = new();
    private int _buildInProgress;

    public bool IsBuilding => Volatile.Read(ref _buildInProgress) != 0;

    public TerrainSurfacePacket[] BuildInitial() =>
        _surfaceCache.BuildInitial(_source, InitialDemoTiles);

    public TerrainSurfaceChangeSet LoadTiles(ReadOnlySpan<TerrainChunkCoord> coordinates) =>
        _surfaceCache.LoadTiles(_source, coordinates);

    public TerrainChunkCoord[] UnloadTiles(ReadOnlySpan<TerrainChunkCoord> coordinates) =>
        _surfaceCache.UnloadTiles(coordinates);

    public TerrainSurfaceChangeSet Commit(TerrainSurfaceBuildResult result) =>
        _surfaceCache.Commit(result);

    public Task<TerrainSurfaceBuildResult> CarveTestSphereAsync() =>
        RebuildAfterEditAsync(() => _source.CarveSphere(
            centerMeters: new Vector3(0f, 0.20f, -1.15f),
            radiusMeters: 0.90f));

    public Task<TerrainSurfaceBuildResult> PaintTestPatchAsync() =>
        RebuildAfterEditAsync(() => _source.PaintSphere(
            centerMeters: new Vector3(-2.6f, 0.20f, 0.5f),
            radiusMeters: 0.75f,
            materialId: 3));

    private Task<TerrainSurfaceBuildResult> RebuildAfterEditAsync(Func<TerrainSampleBounds> edit)
    {
        if (Interlocked.CompareExchange(ref _buildInProgress, 1, 0) != 0)
            return Task.FromResult(TerrainSurfaceBuildResult.Empty);

        TerrainSampleBounds dirty;
        try
        {
            dirty = edit();
        }
        catch
        {
            Volatile.Write(ref _buildInProgress, 0);
            throw;
        }

        if (dirty.IsEmpty)
        {
            Volatile.Write(ref _buildInProgress, 0);
            return Task.FromResult(TerrainSurfaceBuildResult.Empty);
        }

        return FinishRebuildAsync(dirty);
    }

    private async Task<TerrainSurfaceBuildResult> FinishRebuildAsync(TerrainSampleBounds dirty)
    {
        try
        {
            return await _surfaceCache.BuildDirtyAsync(_source, dirty).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _buildInProgress, 0);
        }
    }
}
