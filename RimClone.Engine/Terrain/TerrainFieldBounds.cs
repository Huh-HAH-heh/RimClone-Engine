namespace RimClone.Engine.Terrain;

internal static class TerrainFieldBounds
{
    private const float MinimumLandformHeight = 1f;
    private const float MaximumLandformHeight = TerrainWorldData.WorldHeightMeters - 1f;
    private const float SurfaceNoiseAmplitude = 0.12f;

    public static TerrainNodeSummary Classify(
        ITerrainDensityView world,
        TerrainSourceNodeKey key,
        in TerrainSampleBounds bounds) =>
        Classify(world, key, bounds, world.Version);

    internal static TerrainNodeSummary Classify(
        ITerrainDensityView world,
        TerrainSourceNodeKey key,
        in TerrainSampleBounds bounds,
        long sourceVersion)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (bounds.IsEmpty)
            throw new ArgumentException("Cannot classify an empty terrain node.", nameof(bounds));

        float spacing = TerrainGrid.SampleSpacingMeters;
        float minX = bounds.MinX * spacing;
        float minY = bounds.MinY * spacing;
        float minZ = bounds.MinZ * spacing;
        float maxX = bounds.MaxX * spacing;
        float maxY = bounds.MaxY * spacing;
        float maxZ = bounds.MaxZ * spacing;

        float minDensity = MinimumLandformHeight - maxY - SurfaceNoiseAmplitude;
        float maxDensity = MaximumLandformHeight - minY + SurfaceNoiseAmplitude;
        float centerX = world.WidthMeters * 0.5f;
        float centerZ = world.DepthMeters * 0.5f;

        bool hasEditedData = world.IntersectsStoredBlocks(bounds);
        bool mayContainCave = TerrainCaveField.IntersectsPotentialCave(
            minX, minY, minZ, maxX, maxY, maxZ, centerX, centerZ);
        bool mayContainCliff = TerrainDensitySource.IntersectsPotentialCliff(
            minX, minY, minZ, maxX, maxY, maxZ, centerX, centerZ);

        TerrainNodeRefinementReason reason = TerrainNodeRefinementReason.None;
        if (minDensity <= 0f && maxDensity >= 0f)
            reason |= TerrainNodeRefinementReason.PotentialSurfaceBand;
        if (mayContainCave)
            reason |= TerrainNodeRefinementReason.PotentialCave;
        if (mayContainCliff)
            reason |= TerrainNodeRefinementReason.PotentialCliff;
        if (hasEditedData)
            reason |= TerrainNodeRefinementReason.EditedData;

        bool provenSolid = !hasEditedData && minDensity > 0f && !mayContainCave;
        bool provenAir = !hasEditedData && maxDensity < 0f && !mayContainCliff;

        TerrainNodeClassification classification;
        short uniformDensity = 0;

        if (provenSolid)
        {
            classification = TerrainNodeClassification.ProvenSolid;
            uniformDensity = TerrainWorldData.QuantizeDensity(minDensity);
        }
        else if (provenAir)
        {
            classification = TerrainNodeClassification.ProvenAir;
            uniformDensity = TerrainWorldData.QuantizeDensity(maxDensity);
        }
        else if (hasEditedData || mayContainCave || mayContainCliff)
        {
            classification = TerrainNodeClassification.Uncertain;
            reason |= TerrainNodeRefinementReason.NoLocalLandformBound;
        }
        else
        {
            classification = TerrainNodeClassification.SurfaceCandidate;
            reason |= TerrainNodeRefinementReason.PotentialSurfaceBand |
                      TerrainNodeRefinementReason.NoLocalLandformBound;
        }

        return new TerrainNodeSummary(
            key, classification, reason, uniformDensity, -1);
    }
}
