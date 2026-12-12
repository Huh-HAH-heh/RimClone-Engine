namespace RimClone.Engine.Terrain;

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
    NodeBudget = 1 << 5
}

internal readonly record struct TerrainSourceNodeKey(
    int X,
    int Y,
    int Z,
    byte Level)
{
    public int IntervalSize => 1 << Level;
}

internal readonly record struct TerrainNodeSummary(
    TerrainSourceNodeKey Key,
    TerrainSampleBounds Samples,
    TerrainNodeClassification Classification,
    TerrainNodeRefinementReason RefinementReason,
    float MinDensity,
    float MaxDensity,
    long SourceVersion);

internal readonly record struct TerrainHierarchyStatistics(
    int GeneratedNodes,
    int LeafNodes,
    int ProvenSolidLeaves,
    int ProvenAirLeaves,
    int SurfaceCandidateLeaves,
    int UncertainLeaves,
    int BudgetLimitedLeaves,
    int FinestLevelReached);

internal sealed class TerrainHierarchyBuildResult
{
    public TerrainNodeSummary[] Leaves { get; }
    public TerrainHierarchyStatistics Statistics { get; }
    public long SourceVersion { get; }
    public bool IsStale { get; }

    public TerrainHierarchyBuildResult(
        TerrainNodeSummary[] leaves,
        TerrainHierarchyStatistics statistics,
        long sourceVersion,
        bool isStale)
    {
        Leaves = leaves;
        Statistics = statistics;
        SourceVersion = sourceVersion;
        IsStale = isStale;
    }
}
