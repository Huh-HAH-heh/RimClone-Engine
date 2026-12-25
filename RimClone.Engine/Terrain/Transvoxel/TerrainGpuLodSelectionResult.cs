namespace RimClone.Engine.Terrain;

internal readonly record struct TerrainGpuLodSelectionResult(
    long SourceVersion,
    int MaximumLod,
    TerrainLodDrawCommand[] Commands,
    TerrainLodDrawCommand[] PriorityRequests,
    TerrainLodSelectionStatistics Statistics,
    bool IsCoarseBootstrap);
