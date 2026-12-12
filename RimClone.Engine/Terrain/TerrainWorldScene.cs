using System.Threading;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainWorldScene
{
    private readonly TerrainWorldData _world = TerrainWorldData.CreateDefault();
    private readonly TerrainSurfacePacket _worldSurfacePacket;
    private TerrainSurfacePacket? _horizontalSlicePacket;
    private TerrainSurfacePacket? _aboveSectionPacket;

    public float HorizontalSliceHeightMeters { get; private set; }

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

            if (_aboveSectionPacket is TerrainSurfacePacket above)
            {
                vertices += above.Positions.Length;
                triangles += above.TriangleCount;
                bytes += TerrainSurfaceCache.GetPacketBytes(above);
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

    public int HorizontalSliceTriangleCount =>
        _horizontalSlicePacket?.TriangleCount ?? 0;

    public int AboveSectionTriangleCount =>
        _aboveSectionPacket?.TriangleCount ?? 0;

    public TerrainWorldScene()
    {
        _worldSurfacePacket = TerrainOverviewBuilder.Build(_world);
    }

    public TerrainSurfacePacket[] BuildInitial() => [_worldSurfacePacket];

    public Task<TerrainHorizontalSliceResult> BuildHorizontalSliceAsync(float heightMeters) =>
        Task.Run(() =>
        {
            long sourceVersion = _world.Version;
            TerrainSurfacePacket? abovePacket = Volatile.Read(ref _aboveSectionPacket);

            // The upper SDF surface is built once for the unchanged world.
            // Its visible lower boundary moves in the fragment shader, so
            // changing the slice height never rebuilds or reuploads this mesh.
            if (abovePacket is null || abovePacket.SourceVersion != sourceVersion)
            {
                TerrainSurfacePacket builtAbovePacket =
                    TerrainAboveSectionBuilder.Build(_world, 0f);

                Interlocked.Exchange(ref _aboveSectionPacket, builtAbovePacket);
                abovePacket = builtAbovePacket;
            }

            TerrainSurfacePacket slicePacket =
                TerrainHorizontalSliceBuilder.Build(_world, heightMeters);

            float snappedHeight = MathF.Round(
                Math.Clamp(heightMeters, 0f, TerrainWorldData.WorldHeightMeters) /
                TerrainGrid.SampleSpacingMeters) * TerrainGrid.SampleSpacingMeters;

            return new TerrainHorizontalSliceResult(
                slicePacket,
                abovePacket,
                snappedHeight,
                slicePacket.SourceVersion);
        });

    public bool IsHorizontalSliceCurrent(
        TerrainHorizontalSliceResult result,
        float requestedHeightMeters)
    {
        float expectedHeight = MathF.Round(
            Math.Clamp(requestedHeightMeters, 0f, TerrainWorldData.WorldHeightMeters) /
            TerrainGrid.SampleSpacingMeters) * TerrainGrid.SampleSpacingMeters;

        return result.SourceVersion == _world.Version &&
               result.Packet.SourceVersion == result.SourceVersion &&
               result.AbovePacket.SourceVersion == result.SourceVersion &&
               MathF.Abs(result.HeightMeters - expectedHeight) < 0.001f;
    }

    public void SetHorizontalSlice(TerrainHorizontalSliceResult result)
    {
        TerrainSurfacePacket packet = result.Packet;
        if (packet.Chunk != new TerrainChunkCoord(-2, -2, -2))
            throw new ArgumentException("Packet is not a world horizontal slice.", nameof(result));

        if (result.AbovePacket.Chunk != new TerrainChunkCoord(-3, -3, -3))
            throw new ArgumentException("Packet is not the upper section surface.", nameof(result));

        _horizontalSlicePacket = packet;
        _aboveSectionPacket = result.AbovePacket;
        HorizontalSliceHeightMeters = result.HeightMeters;
    }

}
