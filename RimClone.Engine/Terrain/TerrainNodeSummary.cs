using System.Numerics;

namespace RimClone.Engine.Terrain;

internal interface ITerrainDensityView
{
    int WidthSamples { get; }
    int HeightSamples { get; }
    int DepthSamples { get; }
    float WidthMeters { get; }
    float DepthMeters { get; }
    Vector3 OriginMeters { get; }
    long Version { get; }

    float GetDensity(int x, int y, int z);
    ushort GetMaterialId(int x, int y, int z, bool knownSolid);
    ushort GetFlags(int x, int y, int z);
    bool IntersectsStoredBlocks(in TerrainSourceNodeKey key);
}

internal enum TerrainNodeClassification : byte
{
    ProvenSolid,
    ProvenAir,
    SurfaceCandidate,
    Uncertain
}

[Flags]
internal enum TerrainNodeRefinementReason : ushort
{
    None = 0,
    PotentialSurfaceBand = 1 << 0,
    PotentialCave = 1 << 1,
    PotentialCliff = 1 << 2,
    EditedData = 1 << 3,
    NoLocalLandformBound = 1 << 4,
    NodeBudget = 1 << 5,
    MaterialBoundary = 1 << 6,
    MinimumResolution = 1 << 7
}

internal readonly record struct TerrainSourceNodeKey(
    int X,
    int Y,
    int Z,
    byte Level)
{
    public int IntervalSize => 1 << Level;
}

/// <summary>
/// Eight quantized density samples in cube-corner order:
/// 000, 100, 110, 010, 001, 101, 111, 011.
/// Exists only for active surface leaves.
/// </summary>
internal readonly record struct TerrainDensityCorners(
    short D000,
    short D100,
    short D110,
    short D010,
    short D001,
    short D101,
    short D111,
    short D011)
{
    public float Get(int index) => index switch
    {
        0 => D000 / TerrainGrid.DensityQuantization,
        1 => D100 / TerrainGrid.DensityQuantization,
        2 => D110 / TerrainGrid.DensityQuantization,
        3 => D010 / TerrainGrid.DensityQuantization,
        4 => D001 / TerrainGrid.DensityQuantization,
        5 => D101 / TerrainGrid.DensityQuantization,
        6 => D111 / TerrainGrid.DensityQuantization,
        7 => D011 / TerrainGrid.DensityQuantization,
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };

    public float Evaluate(float x, float y, float z)
    {
        float d000 = D000 / TerrainGrid.DensityQuantization;
        float d100 = D100 / TerrainGrid.DensityQuantization;
        float d110 = D110 / TerrainGrid.DensityQuantization;
        float d010 = D010 / TerrainGrid.DensityQuantization;
        float d001 = D001 / TerrainGrid.DensityQuantization;
        float d101 = D101 / TerrainGrid.DensityQuantization;
        float d111 = D111 / TerrainGrid.DensityQuantization;
        float d011 = D011 / TerrainGrid.DensityQuantization;

        float z0 = Lerp(
            Lerp(d000, d100, x),
            Lerp(d010, d110, x),
            y);
        float z1 = Lerp(
            Lerp(d001, d101, x),
            Lerp(d011, d111, x),
            y);
        return Lerp(z0, z1, z);
    }

    /// <summary>
    /// Gradient of the trilinear reconstruction in world-distance units.
    /// intervalMeters is the full edge length of this node.
    /// </summary>
    public Vector3 Gradient(float x, float y, float z, float intervalMeters)
    {
        float d000 = D000 / TerrainGrid.DensityQuantization;
        float d100 = D100 / TerrainGrid.DensityQuantization;
        float d110 = D110 / TerrainGrid.DensityQuantization;
        float d010 = D010 / TerrainGrid.DensityQuantization;
        float d001 = D001 / TerrainGrid.DensityQuantization;
        float d101 = D101 / TerrainGrid.DensityQuantization;
        float d111 = D111 / TerrainGrid.DensityQuantization;
        float d011 = D011 / TerrainGrid.DensityQuantization;

        float dx0 = Lerp(d100 - d000, d110 - d010, y);
        float dx1 = Lerp(d101 - d001, d111 - d011, y);
        float dy0 = Lerp(d010 - d000, d110 - d100, x);
        float dy1 = Lerp(d011 - d001, d111 - d101, x);
        float dz0 = Lerp(d001 - d000, d101 - d100, x);
        float dz1 = Lerp(d011 - d010, d111 - d110, x);
        float inverseInterval = 1f / Math.Max(intervalMeters, 1e-6f);

        return new Vector3(
            Lerp(dx0, dx1, z) * inverseInterval,
            Lerp(dy0, dy1, z) * inverseInterval,
            Lerp(dz0, dz1, y) * inverseInterval);
    }

    public float SurfaceError(
        float actual,
        float interpolated,
        float x,
        float y,
        float z,
        float intervalMeters)
    {
        Vector3 gradient = Gradient(x, y, z, intervalMeters);
        return MathF.Abs(actual - interpolated) /
               MathF.Max(gradient.Length(), 0.05f);
    }

    private static float Lerp(float a, float b, float t) =>
        a + (b - a) * t;
}

/// <summary>
/// Compact leaf metadata. Uniform solid/air leaves store one density value;
/// only active surface leaves reference eight corner values in a separate array.
/// </summary>
internal readonly record struct TerrainNodeSummary(
    TerrainSourceNodeKey Key,
    TerrainNodeClassification Classification,
    TerrainNodeRefinementReason RefinementReason,
    short UniformDensity,
    int DensityCornerIndex)
{
    public bool HasSurfaceData =>
        Classification is TerrainNodeClassification.SurfaceCandidate or
            TerrainNodeClassification.Uncertain;
}

internal readonly record struct TerrainHierarchyStatistics(
    int GeneratedNodes,
    int LeafNodes,
    int ProvenSolidLeaves,
    int ProvenAirLeaves,
    int SurfaceCandidateLeaves,
    int UncertainLeaves,
    int BudgetLimitedLeaves,
    int FinestLevelReached,
    long StoredCornerValues,
    long DenseEquivalentSamples,
    float MaxInterpolationErrorMeters)
{
    public double ApproximateSampleReduction =>
        StoredCornerValues <= 0
            ? 0d
            : 1d - Math.Min(1d, StoredCornerValues / (double)Math.Max(1, DenseEquivalentSamples));
}

internal sealed class TerrainHierarchyBuildResult
{
    private readonly Dictionary<TerrainSourceNodeKey, int> _leafLookup;

    public TerrainNodeSummary[] Leaves { get; }
    public TerrainDensityCorners[] DensityCorners { get; }
    public TerrainHierarchyStatistics Statistics { get; }
    public long SourceVersion { get; }
    public bool IsStale { get; }
    public TerrainSourceNodeKey RootKey { get; }
    public int MinimumLevel { get; }

    public TerrainHierarchyBuildResult(
        TerrainNodeSummary[] leaves,
        TerrainDensityCorners[] densityCorners,
        TerrainHierarchyStatistics statistics,
        long sourceVersion,
        bool isStale,
        TerrainSourceNodeKey rootKey,
        int minimumLevel)
    {
        Leaves = leaves;
        DensityCorners = densityCorners;
        Statistics = statistics;
        SourceVersion = sourceVersion;
        IsStale = isStale;
        RootKey = rootKey;
        MinimumLevel = minimumLevel;
        _leafLookup = new Dictionary<TerrainSourceNodeKey, int>(leaves.Length);

        for (int i = 0; i < leaves.Length; i++)
            _leafLookup.Add(leaves[i].Key, i);
    }

    public TerrainDensityCorners GetDensityCorners(in TerrainNodeSummary leaf)
    {
        if ((uint)leaf.DensityCornerIndex >= (uint)DensityCorners.Length)
            throw new InvalidOperationException("Surface leaf has no stored density corners.");

        return DensityCorners[leaf.DensityCornerIndex];
    }

    public bool TryGetLeafAt(
        int x,
        int y,
        int z,
        out TerrainNodeSummary leaf)
    {
        int rootSize = RootKey.IntervalSize;
        if (x < RootKey.X || y < RootKey.Y || z < RootKey.Z ||
            x >= RootKey.X + rootSize ||
            y >= RootKey.Y + rootSize ||
            z >= RootKey.Z + rootSize)
        {
            leaf = default;
            return false;
        }

        int minLevel = Math.Min(MinimumLevel, RootKey.Level);
        for (int level = RootKey.Level; level >= minLevel; level--)
        {
            int size = 1 << level;
            int nodeX = RootKey.X + (x - RootKey.X) / size * size;
            int nodeY = RootKey.Y + (y - RootKey.Y) / size * size;
            int nodeZ = RootKey.Z + (z - RootKey.Z) / size * size;

            if (_leafLookup.TryGetValue(
                    new TerrainSourceNodeKey(nodeX, nodeY, nodeZ, (byte)level),
                    out int index))
            {
                leaf = Leaves[index];
                return true;
            }
        }

        leaf = default;
        return false;
    }

    public bool TryGetDensity(int x, int y, int z, out float density)
    {
        if (!TryGetLeafAt(x, y, z, out TerrainNodeSummary leaf))
        {
            density = 0f;
            return false;
        }

        if (!leaf.HasSurfaceData)
        {
            density = leaf.UniformDensity / TerrainGrid.DensityQuantization;
            return true;
        }

        TerrainDensityCorners corners = GetDensityCorners(leaf);
        int size = leaf.Key.IntervalSize;
        density = corners.Evaluate(
            Math.Clamp((x - leaf.Key.X) / (float)size, 0f, 1f),
            Math.Clamp((y - leaf.Key.Y) / (float)size, 0f, 1f),
            Math.Clamp((z - leaf.Key.Z) / (float)size, 0f, 1f));
        return true;
    }
}
