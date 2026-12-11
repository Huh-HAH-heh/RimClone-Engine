using System.Numerics;
using System.Threading;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainDemoScene
{
    private const float ShowcaseHalfLengthMeters = 64f;
    private const float ShowcaseHalfDepthMeters = 12.8f;

    private readonly TerrainWorldData _source = TerrainWorldData.CreateRimClone();
    private readonly TerrainSurfaceCache _surfaceCache = new();
    private TerrainSurfacePacket _overviewPacket;
    private int _buildInProgress;
    private int _densityBuildInProgress;

    public bool IsBuilding =>
        Volatile.Read(ref _buildInProgress) != 0 ||
        Volatile.Read(ref _densityBuildInProgress) != 0;

    public int StoredBlockCount => _source.StoredBlockCount;
    public int LoadedTileCount => _surfaceCache.LoadedTileCount;
    public TerrainStorageStatistics StorageStatistics => _source.GetStorageStatistics();
    public TerrainMeshStatistics MeshStatistics
    {
        get
        {
            TerrainMeshStatistics cached = _surfaceCache.Statistics;
            return cached with
            {
                PacketCount = cached.PacketCount + 1,
                Vertices = cached.Vertices + _overviewPacket.Positions.Length,
                Triangles = cached.Triangles + _overviewPacket.TriangleCount,
                CpuBytes = cached.CpuBytes + TerrainSurfaceCache.GetPacketBytes(_overviewPacket)
            };
        }
    }

    public TerrainDemoScene()
    {
        _overviewPacket = TerrainOverviewBuilder.Build(_source);
    }

    public TerrainSurfacePacket[] BuildInitial() => [_overviewPacket];

    public async Task<TerrainSurfaceChangeSet> BuildDensityShowcaseAsync()
    {
        if (Interlocked.CompareExchange(ref _densityBuildInProgress, 1, 0) != 0)
            return TerrainSurfaceChangeSet.Empty;

        try
        {
            int centerX = _source.WidthCells / 2;
            int centerZ = _source.DepthCells / 2;
            int halfLength = (int)MathF.Round(ShowcaseHalfLengthMeters / TerrainGrid.SampleSpacingMeters);
            int halfDepth = (int)MathF.Round(ShowcaseHalfDepthMeters / TerrainGrid.SampleSpacingMeters);

            var clip = new TerrainVolumeClip(
                centerX - halfLength,
                centerX + halfLength,
                centerZ - halfDepth,
                centerZ + halfDepth);

            // Neighbour tiles own the zero-crossing edges that form the four
            // exposed section walls along the clip boundary.
            int minTileX = clip.MinX / TerrainGrid.RenderTileCells - 1;
            int maxTileX = clip.MaxX / TerrainGrid.RenderTileCells;
            int minTileZ = clip.MinZ / TerrainGrid.RenderTileCells - 1;
            int maxTileZ = clip.MaxZ / TerrainGrid.RenderTileCells;
            int maxTileY = (_source.HeightCells - 1) / TerrainGrid.RenderTileCells;

            var coordinates = new TerrainChunkCoord[
                (maxTileX - minTileX + 1) *
                (maxTileZ - minTileZ + 1) *
                (maxTileY + 1)];

            int index = 0;
            for (int y = 0; y <= maxTileY; y++)
            for (int z = minTileZ; z <= maxTileZ; z++)
            for (int x = minTileX; x <= maxTileX; x++)
                coordinates[index++] = new TerrainChunkCoord(x, y, z);

            return await _surfaceCache.LoadTilesAsync(_source, coordinates, clip).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _densityBuildInProgress, 0);
        }
    }

    public TerrainSurfacePacket[] GetDensityPackets() =>
        _surfaceCache.GetLoadedPackets();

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
