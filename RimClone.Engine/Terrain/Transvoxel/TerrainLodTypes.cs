using System.Numerics;
using RimClone.Engine.Graphics;

namespace RimClone.Engine.Terrain;

/// <summary>Face order is part of the Transvoxel transition-mask contract.</summary>
internal enum TerrainCubeFace : byte
{
    NegativeX,
    PositiveX,
    NegativeY,
    PositiveY,
    NegativeZ,
    PositiveZ
}

internal static class TerrainCubeFaceExtensions
{
    public static int Axis(this TerrainCubeFace face) => (int)face >> 1;
    public static bool IsPositive(this TerrainCubeFace face) => ((int)face & 1) != 0;

    public static TerrainLodNodeKey Neighbour(
        this TerrainLodNodeKey key,
        TerrainCubeFace face)
    {
        return face switch
        {
            TerrainCubeFace.NegativeX => key with { X = key.X - 1 },
            TerrainCubeFace.PositiveX => key with { X = key.X + 1 },
            TerrainCubeFace.NegativeY => key with { Y = key.Y - 1 },
            TerrainCubeFace.PositiveY => key with { Y = key.Y + 1 },
            TerrainCubeFace.NegativeZ => key with { Z = key.Z - 1 },
            TerrainCubeFace.PositiveZ => key with { Z = key.Z + 1 },
            _ => throw new ArgumentOutOfRangeException(nameof(face))
        };
    }
}

/// <summary>
/// Octree node identity. Coordinates are on the node's own chunk grid;
/// the covered source-space interval is ChunkCells * 2^Lod.
/// </summary>
internal readonly record struct TerrainLodNodeKey(int Lod, int X, int Y, int Z)
{
    // Do not use the synthesized record ToString here: it also prints the
    // computed Parent property, whose value is another TerrainLodNodeKey.
    // That creates unbounded Parent -> ToString recursion in diagnostics.
    public override string ToString() => $"Lod={Lod}, X={X}, Y={Y}, Z={Z}";

    public int Step => 1 << Lod;

    public int SizeCells(int chunkCells) => checked(chunkCells << Lod);

    public TerrainSampleBounds Bounds(int chunkCells)
    {
        int size = SizeCells(chunkCells);
        int minX = checked(X * size);
        int minY = checked(Y * size);
        int minZ = checked(Z * size);
        return new TerrainSampleBounds(
            minX, minY, minZ,
            minX + size, minY + size, minZ + size);
    }

    public TerrainLodNodeKey Parent =>
        new(Lod + 1, X >> 1, Y >> 1, Z >> 1);

    public TerrainLodNodeKey Child(int childIndex)
    {
        if ((uint)childIndex >= 8u)
            throw new ArgumentOutOfRangeException(nameof(childIndex));

        return new TerrainLodNodeKey(
            Lod - 1,
            (X << 1) | (childIndex & 1),
            (Y << 1) | ((childIndex >> 1) & 1),
            (Z << 1) | ((childIndex >> 2) & 1));
    }

    public bool Contains(in TerrainLodNodeKey child, int chunkCells)
    {
        if (child.Lod >= Lod)
            return false;

        int shift = Lod - child.Lod;
        return (child.X >> shift) == X &&
               (child.Y >> shift) == Y &&
               (child.Z >> shift) == Z;
    }
}

internal readonly record struct TerrainLodRootKey(int X, int Y, int Z);

internal readonly record struct TerrainLodDrawCommand(
    TerrainLodNodeKey Node,
    byte TransitionMask);

internal readonly record struct TerrainLodCamera(
    Vector3 Position,
    int ViewportHeight,
    float VerticalFovRadians,
    float TargetErrorPixels);

internal readonly record struct TerrainLodSelectionStatistics(
    int RootCount,
    int LeafCount,
    int BalancedSplits,
    int Lod0,
    int Lod1,
    int Lod2,
    int Lod3,
    double MaximumProjectedErrorPixels)
{
    public int EvaluatedNodes { get; init; }
    public int FeatureSplitNodes { get; init; }
    public int ProjectionSplitNodes { get; init; }
    public int TopologySplitNodes { get; init; }
    public int CameraCandidateNodes { get; init; }
}

internal readonly record struct TerrainLodSelectionResult(
    TerrainLodDrawCommand[] Chunks,
    TerrainLodSelectionStatistics Statistics,
    ulong Signature = 0,
    HashSet<TerrainLodDrawCommand>? CommandSet = null,
    Dictionary<TerrainLodNodeKey, TerrainLodDrawCommand>? NodeLookup = null)
{
    public HashSet<TerrainLodNodeKey>? SurfaceFreeNodes { get; init; }
}

internal readonly record struct TerrainLodMeshPacket(
    TerrainLodNodeKey Node,
    byte TransitionMask,
    Vector3[] Positions,
    Vector3[] Normals,
    uint[] Indices,
    ushort[] MaterialIds,
    ushort[] Flags,
    long SourceVersion,
    ulong GeometryHash)
{
    // CPU-only GPU-buffer preparation is produced by the meshing worker.
    // Vulkan resource creation and upload remain on the render thread.
    public TerrainGpuMeshData? PreparedGpuMesh { get; init; }
    public TerrainGpuSourceSampleBlock? GpuSourceSamples { get; init; }
    public int TriangleCount => Indices.Length / 3;
}
