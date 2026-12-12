namespace RimClone.Engine.Terrain;

internal sealed class TerrainWorldScene
{
    private readonly TerrainWorldData _world;
    private readonly TerrainSurfacePacket _worldSurfacePacket;

    public TerrainStorageStatistics StorageStatistics => _world.GetStorageStatistics();

    public TerrainMeshStatistics MeshStatistics => new(
        1,
        1,
        _worldSurfacePacket.Positions.Length,
        _worldSurfacePacket.TriangleCount,
        TerrainSurfaceCache.GetPacketBytes(_worldSurfacePacket));

    public int SurfaceTriangleCount => _worldSurfacePacket.TriangleCount;
    public int SurfaceVertexCount => _worldSurfacePacket.Positions.Length;

    public TerrainWorldScene()
    {
        _world = TerrainWorldData.CreateDefault();
        _worldSurfacePacket = TerrainWorldSurfaceBuilder.Build(_world);
    }

    public TerrainSurfacePacket[] BuildInitial() => [_worldSurfacePacket];
}
