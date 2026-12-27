using System.Numerics;

namespace RimClone.Engine.Terrain;

/// <summary>
/// One default scalar field for all solid/air and surface queries.
/// The sparse global block map in TerrainWorldData only overrides edited samples.
/// </summary>
internal static class TerrainDensitySource
{
    // The active source grid is one metre. Keep detail noise below 0.25 cycles/metre
    // (four source samples per period) to prevent the former 0.8 frequency from aliasing.
    internal const float SurfaceDetailNoiseFrequency = 0.08f;
    internal const float SurfaceDetailNoiseAmplitudeMeters = 0.12f;
    internal const float SurfaceDetailNoiseFadeStartMeters = 0.65f;
    internal const float SurfaceDetailNoiseFadeEndMeters = 1.65f;

    internal static float GetSurfaceDetailNoiseWeight(float baseDensity) =>
        1f - TerrainNoise.SmoothStep(
            SurfaceDetailNoiseFadeStartMeters,
            SurfaceDetailNoiseFadeEndMeters,
            MathF.Abs(baseDensity));

    internal static bool IntersectsPotentialCliff(
        float minX, float minY, float minZ,
        float maxX, float maxY, float maxZ,
        float centerX, float centerZ) =>
        IntersectsPotentialCliffHorizontal(minX, minZ, maxX, maxZ, centerX, centerZ) &&
        maxY >= 0f && minY <= 99f;

    internal static ulong AddPotentialCliffVerticalTiles(
        ulong mask, float minX, float minZ, float maxX, float maxZ,
        float centerX, float centerZ, int tileCountY)
    {
        if (!IntersectsPotentialCliffHorizontal(minX, minZ, maxX, maxZ, centerX, centerZ))
            return mask;

        return TerrainVerticalTileMask.AddRange(mask, 0f, 99f, tileCountY);
    }

    private static bool IntersectsPotentialCliffHorizontal(
        float minX, float minZ, float maxX, float maxZ, float centerX, float centerZ) =>
        maxX >= centerX - 62f && minX <= centerX + 62f &&
        maxZ >= centerZ - 10f && minZ <= centerZ + 10f;

    public static float GetDensity(
        int x,
        int y,
        int z,
        Vector3 origin,
        float widthMeters,
        float depthMeters) =>
        GetDensity(
            origin + new Vector3(x, y, z) * TerrainGrid.SampleSpacingMeters,
            origin,
            widthMeters,
            depthMeters);

    /// <summary>
    /// Evaluates the procedural field at an arbitrary world-space position.
    /// Adaptive source cells can choose their own sample locations without
    /// first constructing a dense finest-resolution volume.
    /// </summary>
    public static float GetDensity(
        Vector3 worldPosition,
        Vector3 origin,
        float widthMeters,
        float depthMeters)
    {
        float localX = worldPosition.X - origin.X;
        float localY = worldPosition.Y - origin.Y;
        float localZ = worldPosition.Z - origin.Z;

        float density = TerrainLandform.EvaluateBaseSolidDistance(
            localX, localY, localZ, widthMeters, depthMeters);

        // Do not gate detail with a hard threshold: that creates a discontinuity
        // in the scalar field at |density| = 0.65 m and aliases into contour bands.
        float detailWeight = GetSurfaceDetailNoiseWeight(density);
        if (detailWeight > 0f)
            density += TerrainNoise.PerlinNoise(
                worldPosition.X * SurfaceDetailNoiseFrequency,
                worldPosition.Z * SurfaceDetailNoiseFrequency,
                1207) * SurfaceDetailNoiseAmplitudeMeters * detailWeight;

        float centerX = widthMeters * 0.5f;
        float centerZ = depthMeters * 0.5f;
        float cliffX = localX - centerX;
        float cliffZ = localZ - centerZ;

        float cliffSolid = float.NegativeInfinity;
        if (MathF.Abs(cliffX) < 62f && MathF.Abs(cliffZ) < 10f &&
            localY > 0f && localY < 99f)
        {
            float wallCenterZ = TerrainNoise.PerlinNoise(cliffX * 0.027f, 0.31f, 1501) * 1.8f;
            const float wallHalfLength = 58f;
            const float wallHalfDepth = 5.4f;
            float wallTop = 91f + TerrainNoise.PerlinNoise(cliffX * 0.025f, cliffZ * 0.06f, 1517) * 5f;

            float endDistance = wallHalfLength - MathF.Abs(cliffX);
            float faceDistance = wallHalfDepth - MathF.Abs(cliffZ - wallCenterZ);
            float verticalDistance = MathF.Min(localY - 3f, wallTop - localY);
            cliffSolid = MathF.Min(endDistance, MathF.Min(faceDistance, verticalDistance));
        }

        float caveInterior = TerrainCaveField.Sample(
            new Vector3(localX, localY, localZ), centerX, centerZ);
        return MathF.Min(MathF.Max(density, cliffSolid), -caveInterior);
    }

    public static ushort GetMaterialId(
        int x,
        int y,
        int z,
        Vector3 origin,
        float widthMeters,
        float depthMeters) =>
        GetMaterialId(
            origin + new Vector3(x, y, z) * TerrainGrid.SampleSpacingMeters,
            origin,
            widthMeters,
            depthMeters);

    public static ushort GetMaterialId(
        Vector3 worldPosition,
        Vector3 origin,
        float widthMeters,
        float depthMeters)
    {
        float localX = worldPosition.X - origin.X;
        float localY = worldPosition.Y - origin.Y;
        float localZ = worldPosition.Z - origin.Z;
        float centerX = widthMeters * 0.5f;
        float centerZ = depthMeters * 0.5f;
        bool insideMassif =
            MathF.Abs(localX - centerX) <= 175f &&
            MathF.Abs(localZ - centerZ) <= 60f;

        if (insideMassif && localY >= 29f && localY < 48f)
            return 2;
        if (insideMassif && localY >= 54f && localY < 92f)
            return 3;
        return 1;
    }
}
