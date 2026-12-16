using System.Numerics;

namespace RimClone.Engine.Terrain;

/// <summary>Air volumes carved from the same global density field.</summary>
internal static class TerrainCaveField
{

    internal static bool IntersectsPotentialCave(
        float minX, float minY, float minZ,
        float maxX, float maxY, float maxZ,
        float centerX, float centerZ)
    {
        // Broad activation gates enclose every cave capsule and ellipsoid.
        return IntersectsBounds(
                   minX, minY, minZ, maxX, maxY, maxZ,
                   centerX - 745f, 22f, centerZ - 56f,
                   centerX + 745f, 52f, centerZ + 56f) ||
               IntersectsBounds(
                   minX, minY, minZ, maxX, maxY, maxZ,
                   centerX - 155f, 48f, centerZ - 52f,
                   centerX + 155f, 77f, centerZ + 52f) ||
               IntersectsBounds(
                   minX, minY, minZ, maxX, maxY, maxZ,
                   centerX - 120f, 64f, centerZ - 42f,
                   centerX + 120f, 92f, centerZ + 42f) ||
               IntersectsBounds(
                   minX, minY, minZ, maxX, maxY, maxZ,
                   centerX - 48f, 34f, centerZ - 30f,
                   centerX + 48f, 100f, centerZ + 30f);
    }

    internal static ulong AddPotentialVerticalTiles(
        ulong mask, float minX, float minZ, float maxX, float maxZ,
        float centerX, float centerZ, int tileCountY)
    {
        if (IntersectsHorizontal(minX, minZ, maxX, maxZ,
                centerX - 745f, centerZ - 56f, centerX + 745f, centerZ + 56f))
            mask = TerrainVerticalTileMask.AddRange(mask, 22f, 52f, tileCountY);

        if (IntersectsHorizontal(minX, minZ, maxX, maxZ,
                centerX - 155f, centerZ - 52f, centerX + 155f, centerZ + 52f))
            mask = TerrainVerticalTileMask.AddRange(mask, 48f, 77f, tileCountY);

        if (IntersectsHorizontal(minX, minZ, maxX, maxZ,
                centerX - 120f, centerZ - 42f, centerX + 120f, centerZ + 42f))
            mask = TerrainVerticalTileMask.AddRange(mask, 64f, 92f, tileCountY);

        if (IntersectsHorizontal(minX, minZ, maxX, maxZ,
                centerX - 48f, centerZ - 30f, centerX + 48f, centerZ + 30f))
            mask = TerrainVerticalTileMask.AddRange(mask, 34f, 100f, tileCountY);

        return mask;
    }

    private static bool IntersectsHorizontal(
        float minX, float minZ, float maxX, float maxZ,
        float featureMinX, float featureMinZ, float featureMaxX, float featureMaxZ) =>
        maxX >= featureMinX && minX <= featureMaxX &&
        maxZ >= featureMinZ && minZ <= featureMaxZ;

    private static bool IntersectsBounds(
        float minX, float minY, float minZ,
        float maxX, float maxY, float maxZ,
        float featureMinX, float featureMinY, float featureMinZ,
        float featureMaxX, float featureMaxY, float featureMaxZ) =>
        maxX >= featureMinX && minX <= featureMaxX &&
        maxY >= featureMinY && minY <= featureMaxY &&
        maxZ >= featureMinZ && minZ <= featureMaxZ;

    internal static float Sample(Vector3 point, float centerX, float centerZ)
    {
        float dx = point.X - centerX;
        float dz = point.Z - centerZ;
        float cave = float.NegativeInfinity;

        // Lower through-gallery follows a fixed S-shaped route from one flank
        // of the massif to the other, passing through the central lower hall.
        if (MathF.Abs(dz) < 56f && point.Y > 22f && point.Y < 52f &&
            MathF.Abs(dx) < 745f)
        {
            cave = MathF.Max(cave, CapsuleInterior(
                point, new Vector3(centerX - 735f, 31f, centerZ + 12f),
                new Vector3(centerX - 500f, 36f, centerZ - 8f), 6.8f));
            cave = MathF.Max(cave, CapsuleInterior(
                point, new Vector3(centerX - 500f, 36f, centerZ - 8f),
                new Vector3(centerX - 245f, 43f, centerZ + 7f), 5.2f));
            cave = MathF.Max(cave, CapsuleInterior(
                point, new Vector3(centerX - 245f, 43f, centerZ + 7f),
                new Vector3(centerX - 78f, 40f, centerZ - 4f), 5.2f));
            cave = MathF.Max(cave, CapsuleInterior(
                point, new Vector3(centerX - 78f, 40f, centerZ - 4f),
                new Vector3(centerX + 74f, 37f, centerZ + 6f), 5.4f));
            cave = MathF.Max(cave, CapsuleInterior(
                point, new Vector3(centerX + 74f, 37f, centerZ + 6f),
                new Vector3(centerX + 285f, 43f, centerZ - 10f), 5.2f));
            cave = MathF.Max(cave, CapsuleInterior(
                point, new Vector3(centerX + 285f, 43f, centerZ - 10f),
                new Vector3(centerX + 510f, 36f, centerZ + 9f), 5.1f));
            cave = MathF.Max(cave, CapsuleInterior(
                point, new Vector3(centerX + 510f, 36f, centerZ + 9f),
                new Vector3(centerX + 735f, 31f, centerZ - 12f), 6.8f));

            cave = MathF.Max(cave, EllipsoidInterior(
                point, new Vector3(centerX, 40f, centerZ),
                new Vector3(23f, 12f, 18f)));

            // Two lower side branches terminate in independent chambers.
            cave = MathF.Max(cave, CapsuleInterior(
                point, new Vector3(centerX - 54f, 38f, centerZ + 2f),
                new Vector3(centerX - 67f, 33f, centerZ + 36f), 3.8f));
            cave = MathF.Max(cave, EllipsoidInterior(
                point, new Vector3(centerX - 68f, 32f, centerZ + 39f),
                new Vector3(11f, 7f, 13f)));
            cave = MathF.Max(cave, CapsuleInterior(
                point, new Vector3(centerX + 49f, 38f, centerZ + 1f),
                new Vector3(centerX + 60f, 34f, centerZ - 34f), 3.6f));
            cave = MathF.Max(cave, EllipsoidInterior(
                point, new Vector3(centerX + 63f, 33f, centerZ - 39f),
                new Vector3(12f, 7f, 12f)));
        }

        // Middle level: one continuous branching gallery and a large cavern.
        if (MathF.Abs(dx) < 155f && MathF.Abs(dz) < 52f &&
            point.Y > 48f && point.Y < 77f)
        {
            cave = MathF.Max(cave, CapsuleInterior(
                point, new Vector3(centerX - 132f, 58f, centerZ - 8f),
                new Vector3(centerX - 43f, 65f, centerZ + 8f), 4.5f));
            cave = MathF.Max(cave, CapsuleInterior(
                point, new Vector3(centerX - 43f, 65f, centerZ + 8f),
                new Vector3(centerX + 42f, 62f, centerZ - 6f), 4.5f));
            cave = MathF.Max(cave, CapsuleInterior(
                point, new Vector3(centerX + 42f, 62f, centerZ - 6f),
                new Vector3(centerX + 132f, 68f, centerZ + 5f), 4.5f));
            cave = MathF.Max(cave, EllipsoidInterior(
                point, new Vector3(centerX, 63f, centerZ),
                new Vector3(25f, 14f, 19f)));

            cave = MathF.Max(cave, CapsuleInterior(
                point, new Vector3(centerX - 68f, 62f, centerZ + 3f),
                new Vector3(centerX - 78f, 57f, centerZ + 31f), 3.5f));
            cave = MathF.Max(cave, EllipsoidInterior(
                point, new Vector3(centerX - 82f, 56f, centerZ + 35f),
                new Vector3(10f, 7f, 12f)));
            cave = MathF.Max(cave, CapsuleInterior(
                point, new Vector3(centerX + 67f, 64f, centerZ - 2f),
                new Vector3(centerX + 78f, 60f, centerZ - 30f), 3.4f));
            cave = MathF.Max(cave, EllipsoidInterior(
                point, new Vector3(centerX + 82f, 59f, centerZ - 34f),
                new Vector3(10f, 7f, 12f)));
        }

        // Upper galleries sit below the summits and connect through shafts.
        if (MathF.Abs(dx) < 120f && MathF.Abs(dz) < 42f &&
            point.Y > 64f && point.Y < 92f)
        {
            cave = MathF.Max(cave, CapsuleInterior(
                point, new Vector3(centerX - 92f, 72f, centerZ),
                new Vector3(centerX - 35f, 77f, centerZ + 5f), 3.8f));
            cave = MathF.Max(cave, CapsuleInterior(
                point, new Vector3(centerX - 35f, 77f, centerZ + 5f),
                new Vector3(centerX + 34f, 74f, centerZ - 4f), 3.8f));
            cave = MathF.Max(cave, CapsuleInterior(
                point, new Vector3(centerX + 34f, 74f, centerZ - 4f),
                new Vector3(centerX + 92f, 70f, centerZ + 1f), 3.8f));
            cave = MathF.Max(cave, EllipsoidInterior(
                point, new Vector3(centerX, 76f, centerZ),
                new Vector3(18f, 8f, 15f)));
        }

        if (MathF.Abs(dx) < 48f && MathF.Abs(dz) < 30f &&
            point.Y > 34f && point.Y < 100f)
        {
            cave = MathF.Max(cave, CapsuleInterior(
                point, new Vector3(centerX - 26f, 40f, centerZ - 2f),
                new Vector3(centerX - 18f, 63f, centerZ - 1f), 4.6f));
            cave = MathF.Max(cave, CapsuleInterior(
                point, new Vector3(centerX + 18f, 63f, centerZ),
                new Vector3(centerX + 18f, 76f, centerZ), 4.5f));
            // The chimney runs above the summit, leaving a natural skylight.
            cave = MathF.Max(cave, CapsuleInterior(
                point, new Vector3(centerX + 1f, 76f, centerZ),
                new Vector3(centerX + 8f, 106f, centerZ + 4f), 3.8f));
        }

        return cave;
    }

    private static float EllipsoidInterior(Vector3 point, Vector3 center, Vector3 radii)
    {
        Vector3 scaled = new(
            (point.X - center.X) / radii.X,
            (point.Y - center.Y) / radii.Y,
            (point.Z - center.Z) / radii.Z);
        return (1f - scaled.Length()) * Math.Min(radii.X, Math.Min(radii.Y, radii.Z));
    }

    private static float CapsuleInterior(Vector3 point, Vector3 start, Vector3 end, float radius)
    {
        Vector3 segment = end - start;
        float lengthSquared = Vector3.Dot(segment, segment);
        float t = lengthSquared > 0f
            ? Math.Clamp(Vector3.Dot(point - start, segment) / lengthSquared, 0f, 1f)
            : 0f;
        Vector3 closest = start + segment * t;
        return radius - Vector3.Distance(point, closest);
    }
}
