using System.Numerics;
using System.Threading;

namespace RimClone.Engine.Terrain;

/// <summary>
/// First integration scene: procedural hills, a horizontal tunnel and a
/// three-dimensional rock bridge. The demo is intentionally small; the source
/// and tile contracts are independent from these dimensions.
/// </summary>
internal sealed class TerrainDemoScene
{
    private readonly TerrainSourceField _source = new(
        widthSamples: 65,
        heightSamples: 33,
        depthSamples: 65,
        originMeters: new Vector3(-6.4f, -2.0f, -6.4f));

    private readonly TerrainSurfaceCache _surfaceCache = new();
    private int _buildInProgress;

    public bool IsBuilding => Volatile.Read(ref _buildInProgress) != 0;

    public TerrainSurfacePacket[] BuildInitial() =>
        _surfaceCache.BuildInitial(_source.CaptureSnapshot());

    public Task<TerrainSurfaceChangeSet> CarveTestSphereAsync()
    {
        if (Interlocked.CompareExchange(ref _buildInProgress, 1, 0) != 0)
            return Task.FromResult(TerrainSurfaceChangeSet.Empty);

        TerrainSampleBounds dirty = _source.CarveSphere(
            centerMeters: new Vector3(0f, 0.20f, -1.15f),
            radiusMeters: 0.90f);

        if (dirty.IsEmpty)
        {
            Volatile.Write(ref _buildInProgress, 0);
            return Task.FromResult(TerrainSurfaceChangeSet.Empty);
        }

        return FinishRebuildAsync(_source.CaptureSnapshot(), dirty);
    }

    private async Task<TerrainSurfaceChangeSet> FinishRebuildAsync(
        TerrainSourceSnapshot snapshot,
        TerrainSampleBounds dirty)
    {
        try
        {
            return await _surfaceCache.RebuildDirtyAsync(snapshot, dirty).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _buildInProgress, 0);
        }
    }
}
