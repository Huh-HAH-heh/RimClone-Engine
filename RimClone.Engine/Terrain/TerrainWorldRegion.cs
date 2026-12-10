using Brutal.Collections;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainWorldRegion
{
    public const int SizeMeters = 192;
    public const int HeightSampleSpacingMeters = 1;
    public const int HeightSamplesPerAxis = SizeMeters / HeightSampleSpacingMeters;
    public const int HeightSampleCount = HeightSamplesPerAxis * HeightSamplesPerAxis;

    private readonly NativeList<ushort> _surfaceHeightDm;
    private readonly Dictionary<TerrainStorageCoord, TerrainStorageBlock> _blocks = new();

    public int RegionX { get; }
    public int RegionZ { get; }

    public TerrainWorldRegion(int regionX, int regionZ)
    {
        RegionX = regionX;
        RegionZ = regionZ;
        _surfaceHeightDm = new NativeList<ushort>(HeightSampleCount);
        _surfaceHeightDm.Count = HeightSampleCount;
    }

    public Span<ushort> SurfaceHeightDm => _surfaceHeightDm.AsSpan();

    public ushort GetSurfaceHeightDm(int localX, int localZ)
    {
        localX = Math.Clamp(localX, 0, HeightSamplesPerAxis - 1);
        localZ = Math.Clamp(localZ, 0, HeightSamplesPerAxis - 1);
        return _surfaceHeightDm.AsSpan()[localX + localZ * HeightSamplesPerAxis];
    }

    public bool TryGetBlock(TerrainStorageCoord localCoord, out TerrainStorageBlock? block) =>
        _blocks.TryGetValue(localCoord, out block);

    public void SetBlock(TerrainStorageCoord localCoord, TerrainStorageBlock block) =>
        _blocks[localCoord] = block;

    public int StoredBlockCount => _blocks.Count;
    internal Dictionary<TerrainStorageCoord, TerrainStorageBlock>.ValueCollection StorageBlocks => _blocks.Values;
}
