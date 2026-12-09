using System.Numerics;
using System.Threading;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainDemoScene
{
    private readonly TerrainWorldData _source = TerrainWorldData.CreateRimClone();
    private readonly TerrainSurfaceCache _surfaceCache = new();
    private TerrainSurfacePacket _overviewPacket;
    private int _buildInProgress;

    public bool IsBuilding => Volatile.Read(ref _buildInProgress) != 0;
    public int StoredBlockCount => _source.StoredBlockCount;
    public int LoadedTileCount => _surfaceCache.LoadedTileCount;

    public TerrainDemoScene()
    {
        _overviewPacket = TerrainOverviewBuilder.Build(_source);
    }

    public TerrainSurfacePacket[] BuildInitial() => [_overviewPacket];

    public TerrainSurfacePacket[] GetRenderPackets()
    {
        TerrainSurfacePacket[] tiles = _surfaceCache.GetLoadedPackets();
        var packets = new TerrainSurfacePacket[tiles.Length + 1];
        packets[0] = _overviewPacket;
        tiles.CopyTo(packets, 1);
        return packets;
    }

    public TerrainSurfaceChangeSet LoadTiles(ReadOnlySpan<TerrainChunkCoord> coordinates) =>
        _surfaceCache.LoadTiles(_source, coordinates);

    public TerrainChunkCoord[] UnloadTiles(ReadOnlySpan<TerrainChunkCoord> coordinates) =>
        _surfaceCache.UnloadTiles(coordinates);

    public TerrainSurfaceChangeSet Commit(TerrainSurfaceBuildResult result)
    {
        TerrainSurfaceChangeSet changes = _surfaceCache.Commit(result);
        if (result.OverviewPacket is null)
            return changes;

        _overviewPacket = result.OverviewPacket;
        var updated = new TerrainSurfacePacket[changes.Updated.Length + 1];
        updated[0] = _overviewPacket;
        changes.Updated.CopyTo(updated, 1);
        return new TerrainSurfaceChangeSet(updated, changes.Removed);
    }

    public Task<TerrainSurfaceBuildResult> CarveTestSphereAsync() =>
        RebuildAfterEditAsync(() => _source.CarveSphere(
            centerMeters: new Vector3(0f, 18f, 0f),
            radiusMeters: 3f));

    public Task<TerrainSurfaceBuildResult> PaintTestPatchAsync() =>
        RebuildAfterEditAsync(() => _source.PaintSphere(
            centerMeters: new Vector3(-2.6f, 18f, 0.5f),
            radiusMeters: 2.5f,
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
            Task<TerrainSurfaceBuildResult> tilesTask = _surfaceCache.BuildDirtyAsync(_source, dirty);
            Task<TerrainSurfacePacket> overviewTask = Task.Run(() => TerrainOverviewBuilder.Build(_source));

            await Task.WhenAll(tilesTask, overviewTask).ConfigureAwait(false);
            return tilesTask.Result with { OverviewPacket = overviewTask.Result };
        }
        finally
        {
            Volatile.Write(ref _buildInProgress, 0);
        }
    }
}
