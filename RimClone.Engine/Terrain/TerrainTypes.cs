using System.Numerics;

namespace RimClone.Engine.Terrain;

internal static class TerrainGrid
{
    public const float SampleSpacingMeters = 0.20f;
    public const float DensityQuantization = 256.0f;
    public const int StorageBrickSize = 16;
    public const int RenderTileCells = 32;
    public const int MesherHalo = 2;
}

internal readonly record struct TerrainChunkCoord(int X, int Y, int Z);

internal readonly record struct TerrainSampleBounds(
    int MinX,
    int MinY,
    int MinZ,
    int MaxX,
    int MaxY,
    int MaxZ)
{
    public static TerrainSampleBounds Empty => new(1, 1, 1, 0, 0, 0);

    public bool IsEmpty =>
        MinX > MaxX || MinY > MaxY || MinZ > MaxZ;

    public TerrainSampleBounds Expand(int amount) =>
        IsEmpty
            ? this
            : new TerrainSampleBounds(
                MinX - amount,
                MinY - amount,
                MinZ - amount,
                MaxX + amount,
                MaxY + amount,
                MaxZ + amount);
}

/// <summary>
/// Renderer-neutral output of one render tile. Positions, normals and indices
/// describe the exact extracted boundary. MaterialId and Flags are per triangle.
/// SourceVersion is diagnostic metadata and is deliberately excluded from the
/// geometry hash.
/// </summary>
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
        TerrainChunkCoord chunk,
        Vector3[] positions,
        Vector3[] normals,
        uint[] indices,
        ushort[] materialIds,
        ushort[] flags,
        long sourceVersion)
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

        if (MaterialIds.Length != Indices.Length / 3 ||
            Flags.Length != MaterialIds.Length)
            throw new InvalidOperationException("Terrain triangle attributes do not match the index count.");

        for (int i = 0; i < Indices.Length; i++)
        {
            if (Indices[i] >= Positions.Length)
                throw new InvalidOperationException("Terrain index references a missing vertex.");
        }
    }

    private ulong CalculateGeometryHash()
    {
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong hash = offset;

        static void Mix(ref ulong hash, uint value)
        {
            hash ^= value;
            hash *= prime;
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
