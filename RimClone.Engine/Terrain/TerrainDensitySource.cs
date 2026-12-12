using System.Numerics;

namespace RimClone.Engine.Terrain;

/// <summary>
/// One default scalar field for all solid/air and surface queries.
/// The sparse global block map in TerrainWorldData only overrides edited samples.
/// </summary>
internal static class TerrainDensitySource
{

    internal static bool IntersectsPotentialCliff(
        float minX, float minY, float minZ,
        float maxX, float maxY, float maxZ,
        float centerX, float centerZ) =>
        maxX >= centerX - 62f && minX <= centerX + 62f &&
        maxY >= 0f && minY <= 99f &&
        maxZ >= centerZ - 10f && minZ <= centerZ + 10f;

    public static float GetDensity(
        int x,
        int y,
        int z,
        Vector3 origin,
        float widthMeters,
        float depthMeters)
    {
        Vector3 p = origin + new Vector3(x, y, z) * TerrainGrid.SampleSpacingMeters;
        float localX = p.X - origin.X;
        float localY = p.Y - origin.Y;
        float localZ = p.Z - origin.Z;

        float density = TerrainLandform.EvaluateBaseSolidDistance(
            localX, localY, localZ, widthMeters, depthMeters);
        if (MathF.Abs(density) < 0.65f)
            density += TerrainNoise.PerlinNoise(p.X * 0.8f, p.Z * 0.8f, 1207) * 0.12f;

        float cliffSolid = GetCliffSolid(localX, localY, localZ, widthMeters, depthMeters);
        return CombineDensity(localX, localY, localZ, widthMeters, depthMeters, density, cliffSolid);
    }

    internal static float GetDensity(
        int x,
        int y,
        int z,
        Vector3 origin,
        float widthMeters,
        float depthMeters,
        TerrainSourceColumnCache columns)
    {
        Vector3 p = origin + new Vector3(x, y, z) * TerrainGrid.SampleSpacingMeters;
        float localX = p.X - origin.X;
        float localY = p.Y - origin.Y;
        float localZ = p.Z - origin.Z;

        TerrainSourceColumn column = columns.Get(x, z);
        float density = column.BaseHeight - localY;
        if (MathF.Abs(density) < 0.65f)
            density += column.SurfaceNoise * 0.12f;

        float cliffSolid = float.NegativeInfinity;
        if (column.HasCliff && localY > 0f && localY < 99f)
        {
            float verticalDistance = MathF.Min(localY - 3f, column.CliffTop - localY);
            cliffSolid = MathF.Min(
                column.CliffEndDistance,
                MathF.Min(column.CliffFaceDistance, verticalDistance));
        }

        return CombineDensity(
            localX, localY, localZ, widthMeters, depthMeters, density, cliffSolid);
    }

    private static float GetCliffSolid(
        float localX,
        float localY,
        float localZ,
        float widthMeters,
        float depthMeters)
    {
        float centerX = widthMeters * 0.5f;
        float centerZ = depthMeters * 0.5f;
        float cliffX = localX - centerX;
        float cliffZ = localZ - centerZ;

        if (MathF.Abs(cliffX) >= 62f || MathF.Abs(cliffZ) >= 10f ||
            localY <= 0f || localY >= 99f)
            return float.NegativeInfinity;

        float wallCenterZ = TerrainNoise.PerlinNoise(
            cliffX * 0.027f, 0.31f, 1501) * 1.8f;
        const float wallHalfLength = 58f;
        const float wallHalfDepth = 5.4f;
        float wallTop = 91f + TerrainNoise.PerlinNoise(
            cliffX * 0.025f, cliffZ * 0.06f, 1517) * 5f;

        float endDistance = wallHalfLength - MathF.Abs(cliffX);
        float faceDistance = wallHalfDepth - MathF.Abs(cliffZ - wallCenterZ);
        float verticalDistance = MathF.Min(localY - 3f, wallTop - localY);
        return MathF.Min(endDistance, MathF.Min(faceDistance, verticalDistance));
    }

    private static float CombineDensity(
        float localX,
        float localY,
        float localZ,
        float widthMeters,
        float depthMeters,
        float density,
        float cliffSolid)
    {
        float caveInterior = TerrainCaveField.Sample(
            new Vector3(localX, localY, localZ),
            widthMeters * 0.5f,
            depthMeters * 0.5f);
        return MathF.Min(MathF.Max(density, cliffSolid), -caveInterior);
    }

    public static ushort GetMaterialId(
        int x,
        int y,
        int z,
        Vector3 origin,
        float widthMeters,
        float depthMeters)
    {
        Vector3 p = origin + new Vector3(x, y, z) * TerrainGrid.SampleSpacingMeters;
        float localX = p.X - origin.X;
        float localY = p.Y - origin.Y;
        float localZ = p.Z - origin.Z;
        float centerX = widthMeters * 0.5f;
        float centerZ = depthMeters * 0.5f;
        bool insideMassif =
            MathF.Abs(localX - centerX) <= 175f &&
            MathF.Abs(localZ - centerZ) <= 60f;

        // Material is metadata on a solid SDF sample, not a second geometry source.
        if (insideMassif && localY >= 29f && localY < 48f)
            return 2;
        if (insideMassif && localY >= 54f && localY < 92f)
            return 3;
        return 1;
    }
}
