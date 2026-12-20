using System.Numerics;
using RimClone.Engine.Graphics;

namespace RimClone.Engine.Terrain;

internal static class TerrainGrid
{
    public const float SampleSpacingMeters = 1.0f;
    public const float DensityQuantization = 256.0f;
    public const int StorageBlockSize = 16;
    public const int RenderTileCells = 8;
    public const int MesherHalo = 2;
    public const int AdaptiveMinimumLevel = 0;
    public const int AdaptiveHierarchyHaloSamples = 1 << AdaptiveMinimumLevel;
}

internal static class TerrainVerticalTileMask
{
    public static ulong Full(int tileCount) =>
        tileCount >= 64 ? ulong.MaxValue : tileCount <= 0 ? 0UL : (1UL << tileCount) - 1UL;

    public static ulong AddRange(ulong mask, float minY, float maxY, int tileCount)
    {
        if (tileCount <= 0)
            return mask;
        if (tileCount > 64)
            return ulong.MaxValue;

        float tileHeight = TerrainGrid.RenderTileCells * TerrainGrid.SampleSpacingMeters;
        float halo = TerrainGrid.MesherHalo * TerrainGrid.SampleSpacingMeters;
        int first = Math.Clamp((int)MathF.Floor((minY - halo) / tileHeight), 0, tileCount - 1);
        int last = Math.Clamp((int)MathF.Floor((maxY + halo) / tileHeight), 0, tileCount - 1);
        for (int y = first; y <= last; y++)
            mask |= 1UL << y;
        return mask;
    }
}

internal readonly record struct TerrainStorageCoord(int X, int Y, int Z);
internal readonly record struct TerrainChunkColumnCoord(int X, int Z);
internal readonly record struct TerrainChunkCoord(int X, int Y, int Z);

internal enum TerrainTriangleSide : byte
{
    Front,
    Back
}
internal readonly record struct TerrainVerticalTileSelection(ulong TileMask, int PreferredTileY);

internal readonly record struct TerrainVolumeClip(int MinX, int MaxX, int MinZ, int MaxZ)
{
    public bool IsValid => MinX >= 0 && MinZ >= 0 && MinX <= MaxX && MinZ <= MaxZ;
    public bool Contains(int x, int z) => x >= MinX && x <= MaxX && z >= MinZ && z <= MaxZ;
}

internal readonly record struct TerrainSampleBounds(
    int MinX, int MinY, int MinZ,
    int MaxX, int MaxY, int MaxZ)
{
    public static TerrainSampleBounds Empty => new(1, 1, 1, 0, 0, 0);
    public bool IsEmpty => MinX > MaxX || MinY > MaxY || MinZ > MaxZ;

    public TerrainSampleBounds Expand(int amount) =>
        IsEmpty ? this : new TerrainSampleBounds(
            MinX - amount, MinY - amount, MinZ - amount,
            MaxX + amount, MaxY + amount, MaxZ + amount);
}

internal sealed class TerrainSurfacePacket
{
    public TerrainChunkCoord Chunk { get; }
    public Vector3[] Positions { get; }
    public Vector3[] Normals { get; }
    public uint[] Indices { get; }
    public ushort[] MaterialIds { get; }
    public ushort[] Flags { get; }
    public long SourceVersion { get; }
    public ulong GeometryHash { get; }
    public TerrainGpuMeshData? PreparedGpuMesh { get; internal set; }
    public TerrainGpuSourceSampleBlock? GpuSourceSamples { get; internal set; }
    public Vector3 BoundsMin { get; }
    public Vector3 BoundsMax { get; }
    public int TriangleCount => Indices.Length / 3;

    public TerrainSurfacePacket(
        TerrainChunkCoord chunk, Vector3[] positions, Vector3[] normals,
        uint[] indices,
        ushort[] materialIds,
        ushort[] flags,
        long sourceVersion,
        ulong? geometryHash = null,
        TerrainGpuSourceSampleBlock? gpuSourceSamples = null)
    {
        Chunk = chunk;
        Positions = positions;
        Normals = normals;
        Indices = indices;
        MaterialIds = materialIds;
        Flags = flags;
        SourceVersion = sourceVersion;
        GpuSourceSamples = gpuSourceSamples;
        Validate();
        if (Positions.Length == 0)
        {
            BoundsMin = Vector3.Zero;
            BoundsMax = Vector3.Zero;
        }
        else
        {
            Vector3 minimum = Positions[0];
            Vector3 maximum = minimum;
            for (int i = 1; i < Positions.Length; i++)
            {
                minimum = Vector3.Min(minimum, Positions[i]);
                maximum = Vector3.Max(maximum, Positions[i]);
            }

            BoundsMin = minimum;
            BoundsMax = maximum;
        }
        GeometryHash = geometryHash ?? CalculateGeometryHash();
    }

    private void Validate()
    {
        if (Positions.Length != Normals.Length)
            throw new InvalidOperationException("Terrain position and normal counts differ.");
        if (Indices.Length % 3 != 0)
            throw new InvalidOperationException("Terrain index count is not triangle-aligned.");
        if (MaterialIds.Length != Indices.Length / 3 || Flags.Length != MaterialIds.Length)
            throw new InvalidOperationException("Terrain triangle attributes do not match the index count.");

        for (int i = 0; i < Indices.Length; i++)
            if (Indices[i] >= Positions.Length)
                throw new InvalidOperationException("Terrain index references a missing vertex.");
    }

    private ulong CalculateGeometryHash()
    {
        ulong hash = 14695981039346656037UL;
        static void Mix(ref ulong hash, uint value)
        {
            hash ^= value;
            hash *= 1099511628211UL;
        }

        foreach (Vector3 position in Positions)
        {
            Mix(ref hash, (uint)BitConverter.SingleToInt32Bits(position.X));
            Mix(ref hash, (uint)BitConverter.SingleToInt32Bits(position.Y));
            Mix(ref hash, (uint)BitConverter.SingleToInt32Bits(position.Z));
        }
        foreach (Vector3 normal in Normals)
        {
            Mix(ref hash, (uint)BitConverter.SingleToInt32Bits(normal.X));
            Mix(ref hash, (uint)BitConverter.SingleToInt32Bits(normal.Y));
            Mix(ref hash, (uint)BitConverter.SingleToInt32Bits(normal.Z));
        }
        foreach (uint index in Indices)
            Mix(ref hash, index);
        for (int i = 0; i < MaterialIds.Length; i++)
        {
            Mix(ref hash, MaterialIds[i]);
            Mix(ref hash, Flags[i]);
        }
        return hash;
    }
}

internal readonly record struct TerrainSurfaceChangeSet(
    TerrainSurfacePacket[] Updated,
    TerrainChunkCoord[] Removed)
{
    public static TerrainSurfaceChangeSet Empty => new([], []);
}

internal readonly record struct TerrainSurfaceBuildResult(
    TerrainChunkCoord[] Coordinates,
    long[] Generations,
    TerrainSurfacePacket?[] Packets,
    TerrainSurfacePacket? OverviewPacket = null)
{
    public static TerrainSurfaceBuildResult Empty => new([], [], [], null);
}


internal readonly record struct TerrainStorageStatistics(
    int WidthSamples, int HeightSamples, int DepthSamples,
    float WidthMeters, float HeightMeters, float DepthMeters,
    long VolumeSamples, long StorageBlockCapacity,
    long DenseDensityBytes, long DenseChannelBytes,
    int StoredBlocks, int DensityBlocks, int MaterialBlocks, int FlagBlocks,
    long DensityBytes, long MaterialBytes, long FlagBytes)
{
    public long EditedPayloadBytes => DensityBytes + MaterialBytes + FlagBytes;
}


internal readonly record struct TerrainMeshStatistics(
    int LoadedTiles, int PacketCount, long Vertices, long Triangles, long CpuBytes);

internal readonly record struct TerrainGpuStatistics(
    int ChunkCount, long Vertices, long Triangles,
    long VertexBytes, long IndexBytes, long CpuIndexBytes = 0);


internal readonly record struct TerrainAdaptiveBuildStatistics(
    int Tiles,
    long GeneratedNodes,
    long LeafNodes,
    long ProvenSolidLeaves,
    long ProvenAirLeaves,
    long SurfaceLeaves,
    long StoredCornerValues,
    long DenseEquivalentSamples,
    int BudgetFallbackTiles,
    float MaxInterpolationErrorMeters)
{
    public double StoredSampleRatio =>
        DenseEquivalentSamples <= 0
            ? 0d
            : StoredCornerValues / (double)DenseEquivalentSamples;
}
