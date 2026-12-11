using RimClone.Engine.Terrain;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainWorldScene
{
    private readonly TerrainWorldData _world = TerrainWorldData.CreateDefault();
    private readonly TerrainSurfacePacket _worldSurfacePacket;
    private TerrainSurfacePacket? _horizontalSlicePacket;

    public TerrainStorageStatistics StorageStatistics => _world.GetStorageStatistics();

    public TerrainMeshStatistics MeshStatistics
    {
        get
        {
            long vertices = _worldSurfacePacket.Positions.Length;
            long triangles = _worldSurfacePacket.TriangleCount;
            long bytes = TerrainSurfaceCache.GetPacketBytes(_worldSurfacePacket);
            int packetCount = 1;

            if (_horizontalSlicePacket is TerrainSurfacePacket slice)
            {
                vertices += slice.Positions.Length;
                triangles += slice.TriangleCount;
                bytes += TerrainSurfaceCache.GetPacketBytes(slice);
                packetCount++;
            }

            return new TerrainMeshStatistics(
                0,
                packetCount,
                vertices,
                triangles,
                bytes);
        }
    }

    public int HorizontalSliceVertexCount =>
        _horizontalSlicePacket?.Positions.Length ?? 0;

    public int HorizontalSliceTriangleCount =>
        _horizontalSlicePacket?.TriangleCount ?? 0;

    public TerrainWorldScene()
    {
        _worldSurfacePacket = TerrainOverviewBuilder.Build(_world);
    }

    public TerrainSurfacePacket[] BuildInitial() => [_worldSurfacePacket];

    public Task<TerrainHorizontalSliceResult> BuildHorizontalSliceAsync(float heightMeters) =>
        Task.Run(() =>
        {
            TerrainSurfacePacket packet = TerrainHorizontalSliceBuilder.Build(_world, heightMeters);
            float snappedHeight = MathF.Round(
                Math.Clamp(heightMeters, 0f, TerrainWorldData.WorldHeightMeters) /
                TerrainGrid.SampleSpacingMeters) * TerrainGrid.SampleSpacingMeters;

            return new TerrainHorizontalSliceResult(packet, snappedHeight, _world.Version);
        });

    public bool IsHorizontalSliceCurrent(
        TerrainHorizontalSliceResult result,
        float requestedHeightMeters)
    {
        float expectedHeight = MathF.Round(
            Math.Clamp(requestedHeightMeters, 0f, TerrainWorldData.WorldHeightMeters) /
            TerrainGrid.SampleSpacingMeters) * TerrainGrid.SampleSpacingMeters;

        return result.SourceVersion == _world.Version &&
               MathF.Abs(result.HeightMeters - expectedHeight) < 0.001f;
    }

    public void SetHorizontalSlice(TerrainHorizontalSliceResult result)
    {
        TerrainSurfacePacket packet = result.Packet;
        if (packet.Chunk != new TerrainChunkCoord(-2, -2, -2))
            throw new ArgumentException("Packet is not a world horizontal slice.", nameof(result));

        _horizontalSlicePacket = packet;
    }

    public void ClearHorizontalSlice() => _horizontalSlicePacket = null;
}
