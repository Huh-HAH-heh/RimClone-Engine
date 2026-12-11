using System.Numerics;

namespace RimClone.Engine.Terrain;

internal static class TerrainGrid
{
    public const float SampleSpacingMeters = 0.20f;
    public const float DensityQuantization = 256.0f;
    public const int StorageBlockSize = 16;
    public const int RegionSizeMeters = 192;
    public const int RenderTileCells = 32;
    public const int MesherHalo = 2;
}

internal readonly record struct TerrainStorageCoord(int X, int Y, int Z);
internal readonly record struct TerrainChunkCoord(int X, int Y, int Z);

internal readonly record struct TerrainVolumeClip(int MinX, int MaxX, int MinZ, int MaxZ)
{
    public bool IsValid => MinX >= 0 && MinZ >= 0 && MinX <= MaxX && MinZ <= MaxZ;
    public bool Contains(int x, int z) => x >= MinX && x <= MaxX && z >= MinZ && z <= MaxZ;
    public bool IsCapSample(int x, int z) =>
        x == MinX || x == MaxX || z == MinZ || z == MaxZ;
}

internal readonly record struct TerrainSectionPlane(Vector3 Normal, float Distance)
{
    public static TerrainSectionPlane Create(
        float heightMeters,
        float tiltDegrees,
        float azimuthDegrees)
    {
        float tilt = Math.Clamp(tiltDegrees, 0f, 89f) * (MathF.PI / 180f);
        float azimuth = azimuthDegrees * (MathF.PI / 180f);
        float sinTilt = MathF.Sin(tilt);

        Vector3 normal = Vector3.Normalize(new Vector3(
            sinTilt * MathF.Cos(azimuth),
            MathF.Cos(tilt),
            sinTilt * MathF.Sin(azimuth)));

        return new TerrainSectionPlane(
            normal,
            normal.Y * heightMeters);
    }

    public ulong Hash
    {
        get
        {
            ulong hash = 14695981039346656037UL;
            Mix(ref hash, (uint)BitConverter.SingleToInt32Bits(Normal.X));
            Mix(ref hash, (uint)BitConverter.SingleToInt32Bits(Normal.Y));
            Mix(ref hash, (uint)BitConverter.SingleToInt32Bits(Normal.Z));
            Mix(ref hash, (uint)BitConverter.SingleToInt32Bits(Distance));
            return hash;
        }
    }

    private static void Mix(ref ulong hash, uint value)
    {
        hash ^= value;
        hash *= 1099511628211UL;
    }
}

internal static class TerrainSurfaceFlags
{
    public const ushort SectionCap = 1 << 0;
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
    public int TriangleCount => Indices.Length / 3;

    public TerrainSurfacePacket(
        TerrainChunkCoord chunk, Vector3[] positions, Vector3[] normals,
        uint[] indices, ushort[] materialIds, ushort[] flags, long sourceVersion)
    {
        Chunk = chunk;
        Positions = positions;
        Normals = normals;
        Indices = indices;
        MaterialIds = materialIds;
        Flags = flags;
        SourceVersion = sourceVersion;
        Validate();
        GeometryHash = CalculateGeometryHash();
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
    int HeightPageSampleSpacingMeters,
    int RegionCount, long MacroHeightSamples, long MacroHeightBytes,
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
    int ChunkCount, long Vertices, long Triangles, long VertexBytes,
    int SectionCapVertices, long SectionCapBytes);
