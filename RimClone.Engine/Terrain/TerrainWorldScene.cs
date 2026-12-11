using RimClone.Engine.Terrain;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainWorldScene
{
    private readonly TerrainWorldData _world = TerrainWorldData.CreateRimClone();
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
                packetCount,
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

    public Task<TerrainSurfacePacket> BuildHorizontalSliceAsync(float heightMeters) =>
        Task.Run(() => TerrainHorizontalSliceBuilder.Build(_world, heightMeters));

    public bool IsHorizontalSliceCurrent(float heightMeters, TerrainSurfacePacket packet) =>
        packet.SourceVersion == _world.Version &&
        MathF.Abs(
            packet.Positions.Length == 0
                ? heightMeters
                : packet.Positions[0].Y - heightMeters) <= 0.11f;

    public void SetHorizontalSlice(TerrainSurfacePacket packet)
    {
        ArgumentNullException.ThrowIfNull(packet);
        if (packet.Chunk != new TerrainChunkCoord(-2, -2, -2))
            throw new ArgumentException("Packet is not a world horizontal slice.", nameof(packet));

        _horizontalSlicePacket = packet;
    }

    public void ClearHorizontalSlice() => _horizontalSlicePacket = null;
}
