namespace RimClone.Engine.Terrain;

internal interface ITerrainDensityView
{
    int WidthSamples { get; }
    int HeightSamples { get; }
    int DepthSamples { get; }
    float WidthMeters { get; }
    float DepthMeters { get; }
    long Version { get; }

    float GetDensity(int x, int y, int z);
    ushort GetMaterialId(int x, int y, int z, bool knownSolid);
    ushort GetFlags(int x, int y, int z);
    bool IntersectsStoredBlocks(in TerrainSampleBounds bounds);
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
/// Stored in a separate compact array only for surface leaves.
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

    private static float Lerp(float a, float b, float t) =>
        a + (b - a) * t;
}

internal readonly record struct TerrainNodeSummary(
    TerrainSourceNodeKey Key,
    TerrainSampleBounds Samples,
    TerrainNodeClassification Classification,
    TerrainNodeRefinementReason RefinementReason,
    float MinDensity,
    float MaxDensity,
    long SourceVersion,
    int DensityCornerIndex,
    float MaxInterpolationErrorMeters)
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
    private readonly Dictionary<TerrainSourceNodeKey, TerrainNodeSummary> _leafLookup;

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
        _leafLookup = new Dictionary<TerrainSourceNodeKey, TerrainNodeSummary>(leaves.Length);

        foreach (TerrainNodeSummary leaf in leaves)
            _leafLookup.Add(leaf.Key, leaf);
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
                    out leaf))
                return true;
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

        if (leaf.Classification == TerrainNodeClassification.ProvenSolid)
        {
            density = leaf.MinDensity;
            return true;
        }

        if (leaf.Classification == TerrainNodeClassification.ProvenAir)
        {
            density = leaf.MaxDensity;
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
