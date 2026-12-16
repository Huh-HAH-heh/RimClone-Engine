using System.Numerics;

namespace RimClone.Engine.Terrain;

/// <summary>Air volumes carved from the same global density field.</summary>
internal static class TerrainCaveField
{
    private readonly record struct CaveCapsule(Vector3 Start, Vector3 End, float Radius);
    private readonly record struct CaveEllipsoid(Vector3 Center, Vector3 Radii);

    private static readonly CaveCapsule[] LowerCapsules =
    [
        new(new(-735f, 31f, 12f), new(-500f, 36f, -8f), 6.8f),
        new(new(-500f, 36f, -8f), new(-245f, 43f, 7f), 5.2f),
        new(new(-245f, 43f, 7f), new(-78f, 40f, -4f), 5.2f),
        new(new(-78f, 40f, -4f), new(74f, 37f, 6f), 5.4f),
        new(new(74f, 37f, 6f), new(285f, 43f, -10f), 5.2f),
        new(new(285f, 43f, -10f), new(510f, 36f, 9f), 5.1f),
        new(new(510f, 36f, 9f), new(735f, 31f, -12f), 6.8f),
        new(new(-54f, 38f, 2f), new(-67f, 33f, 36f), 3.8f),
        new(new(49f, 38f, 1f), new(60f, 34f, -34f), 3.6f)
    ];

    private static readonly CaveEllipsoid[] LowerEllipsoids =
    [
        new(new(0f, 40f, 0f), new(23f, 12f, 18f)),
        new(new(-68f, 32f, 39f), new(11f, 7f, 13f)),
        new(new(63f, 33f, -39f), new(12f, 7f, 12f))
    ];

    private static readonly CaveCapsule[] MiddleCapsules =
    [
        new(new(-132f, 58f, -8f), new(-43f, 65f, 8f), 4.5f),
        new(new(-43f, 65f, 8f), new(42f, 62f, -6f), 4.5f),
        new(new(42f, 62f, -6f), new(132f, 68f, 5f), 4.5f),
        new(new(-68f, 62f, 3f), new(-78f, 57f, 31f), 3.5f),
        new(new(67f, 64f, -2f), new(78f, 60f, -30f), 3.4f)
    ];

    private static readonly CaveEllipsoid[] MiddleEllipsoids =
    [
        new(new(0f, 63f, 0f), new(25f, 14f, 19f)),
        new(new(-82f, 56f, 35f), new(10f, 7f, 12f)),
        new(new(82f, 59f, -34f), new(10f, 7f, 12f))
    ];

    private static readonly CaveCapsule[] UpperCapsules =
    [
        new(new(-92f, 72f, 0f), new(-35f, 77f, 5f), 3.8f),
        new(new(-35f, 77f, 5f), new(34f, 74f, -4f), 3.8f),
        new(new(34f, 74f, -4f), new(92f, 70f, 1f), 3.8f)
    ];

    private static readonly CaveEllipsoid[] UpperEllipsoids =
    [
        new(new(0f, 76f, 0f), new(18f, 8f, 15f))
    ];

    private static readonly CaveCapsule[] ShaftCapsules =
    [
        new(new(-26f, 40f, -2f), new(-18f, 63f, -1f), 4.6f),
        new(new(18f, 63f, 0f), new(18f, 76f, 0f), 4.5f),
        new(new(1f, 76f, 0f), new(8f, 106f, 4f), 3.8f)
    ];

    internal static bool IntersectsPotentialCave(
        float minX, float minY, float minZ,
        float maxX, float maxY, float maxZ,
        float centerX, float centerZ)
    {
        Vector3 offset = new(centerX, 0f, centerZ);

        if (IntersectsBounds(
                minX, minY, minZ, maxX, maxY, maxZ,
                centerX - 745f, 22f, centerZ - 56f,
                centerX + 745f, 52f, centerZ + 56f) &&
            IntersectsShapes(minX, minY, minZ, maxX, maxY, maxZ,
                offset, LowerCapsules, LowerEllipsoids))
            return true;

        if (IntersectsBounds(
                minX, minY, minZ, maxX, maxY, maxZ,
                centerX - 155f, 48f, centerZ - 52f,
                centerX + 155f, 77f, centerZ + 52f) &&
            IntersectsShapes(minX, minY, minZ, maxX, maxY, maxZ,
                offset, MiddleCapsules, MiddleEllipsoids))
            return true;

        if (IntersectsBounds(
                minX, minY, minZ, maxX, maxY, maxZ,
                centerX - 120f, 64f, centerZ - 42f,
                centerX + 120f, 92f, centerZ + 42f) &&
            IntersectsShapes(minX, minY, minZ, maxX, maxY, maxZ,
                offset, UpperCapsules, UpperEllipsoids))
            return true;

        return IntersectsBounds(
                   minX, minY, minZ, maxX, maxY, maxZ,
                   centerX - 48f, 34f, centerZ - 30f,
                   centerX + 48f, 100f, centerZ + 30f) &&
               IntersectsShapes(minX, minY, minZ, maxX, maxY, maxZ,
                   offset, ShaftCapsules, ReadOnlySpan<CaveEllipsoid>.Empty);
    }

    internal static ulong AddPotentialVerticalTiles(
        ulong mask, float minX, float minZ, float maxX, float maxZ,
        float centerX, float centerZ, int tileCountY)
    {
        if (tileCountY <= 0)
            return mask;
        if (tileCountY > 64)
            return ulong.MaxValue;

        Vector3 offset = new(centerX, 0f, centerZ);
        ulong candidates = 0UL;

        // Build a conservative Y mask only from cave shapes whose horizontal
        // bounds overlap this X/Z column. Exact capsule/ellipsoid tests below
        // preserve the previous selection result without scanning every layer.
        candidates = AddShapeVerticalCandidates(
            candidates, minX, minZ, maxX, maxZ, offset,
            LowerCapsules, LowerEllipsoids, tileCountY);
        candidates = AddShapeVerticalCandidates(
            candidates, minX, minZ, maxX, maxZ, offset,
            MiddleCapsules, MiddleEllipsoids, tileCountY);
        candidates = AddShapeVerticalCandidates(
            candidates, minX, minZ, maxX, maxZ, offset,
            UpperCapsules, UpperEllipsoids, tileCountY);
        candidates = AddShapeVerticalCandidates(
            candidates, minX, minZ, maxX, maxZ, offset,
            ShaftCapsules, ReadOnlySpan<CaveEllipsoid>.Empty, tileCountY);

        float tileHeight = TerrainGrid.RenderTileCells * TerrainGrid.SampleSpacingMeters;
        float halo = TerrainGrid.AdaptiveHierarchyHaloSamples * TerrainGrid.SampleSpacingMeters;
        while (candidates != 0UL)
        {
            int tileY = System.Numerics.BitOperations.TrailingZeroCount(candidates);
            candidates &= candidates - 1UL;

            float tileMinY = tileY * tileHeight - halo;
            float tileMaxY = (tileY + 1) * tileHeight + halo;
            if (IntersectsPotentialCave(
                    minX, tileMinY, minZ, maxX, tileMaxY, maxZ,
                    centerX, centerZ))
                mask |= 1UL << tileY;
        }

        return mask;
    }

    private static ulong AddShapeVerticalCandidates(
        ulong mask,
        float minX,
        float minZ,
        float maxX,
        float maxZ,
        Vector3 offset,
        ReadOnlySpan<CaveCapsule> capsules,
        ReadOnlySpan<CaveEllipsoid> ellipsoids,
        int tileCountY)
    {
        for (int i = 0; i < capsules.Length; i++)
        {
            CaveCapsule capsule = capsules[i];
            Vector3 start = capsule.Start + offset;
            Vector3 end = capsule.End + offset;
            float radius = capsule.Radius;

            if (maxX < Math.Min(start.X, end.X) - radius ||
                minX > Math.Max(start.X, end.X) + radius ||
                maxZ < Math.Min(start.Z, end.Z) - radius ||
                minZ > Math.Max(start.Z, end.Z) + radius)
                continue;

            mask = TerrainVerticalTileMask.AddRange(
                mask,
                Math.Min(start.Y, end.Y) - radius,
                Math.Max(start.Y, end.Y) + radius,
                tileCountY);
        }

        for (int i = 0; i < ellipsoids.Length; i++)
        {
            CaveEllipsoid ellipsoid = ellipsoids[i];
            Vector3 center = ellipsoid.Center + offset;
            Vector3 radii = ellipsoid.Radii;

            if (maxX < center.X - radii.X ||
                minX > center.X + radii.X ||
                maxZ < center.Z - radii.Z ||
                minZ > center.Z + radii.Z)
                continue;

            mask = TerrainVerticalTileMask.AddRange(
                mask,
                center.Y - radii.Y,
                center.Y + radii.Y,
                tileCountY);
        }

        return mask;
    }

    private static bool IntersectsShapes(
        float minX, float minY, float minZ,
        float maxX, float maxY, float maxZ,
        Vector3 offset,
        ReadOnlySpan<CaveCapsule> capsules,
        ReadOnlySpan<CaveEllipsoid> ellipsoids)
    {
        for (int i = 0; i < capsules.Length; i++)
        {
            CaveCapsule capsule = capsules[i];
            if (CapsuleIntersectsAabb(
                    capsule.Start + offset, capsule.End + offset, capsule.Radius,
                    minX, minY, minZ, maxX, maxY, maxZ))
                return true;
        }

        for (int i = 0; i < ellipsoids.Length; i++)
        {
            CaveEllipsoid ellipsoid = ellipsoids[i];
            if (EllipsoidIntersectsAabb(
                    ellipsoid.Center + offset, ellipsoid.Radii,
                    minX, minY, minZ, maxX, maxY, maxZ))
                return true;
        }

        return false;
    }

    private static bool EllipsoidIntersectsAabb(
        Vector3 center, Vector3 radii,
        float minX, float minY, float minZ,
        float maxX, float maxY, float maxZ)
    {
        float dx = DistanceToInterval(center.X, minX, maxX) / radii.X;
        float dy = DistanceToInterval(center.Y, minY, maxY) / radii.Y;
        float dz = DistanceToInterval(center.Z, minZ, maxZ) / radii.Z;
        return dx * dx + dy * dy + dz * dz <= 1.0001f;
    }

    private static bool CapsuleIntersectsAabb(
        Vector3 start, Vector3 end, float radius,
        float minX, float minY, float minZ,
        float maxX, float maxY, float maxZ)
    {
        Vector3 delta = end - start;
        Span<float> cuts = stackalloc float[8];
        cuts[0] = 0f;
        cuts[1] = 1f;
        int cutCount = 2;

        AddCut(start.X, delta.X, minX, maxX, cuts, ref cutCount);
        AddCut(start.Y, delta.Y, minY, maxY, cuts, ref cutCount);
        AddCut(start.Z, delta.Z, minZ, maxZ, cuts, ref cutCount);

        for (int i = 1; i < cutCount; i++)
        {
            float value = cuts[i];
            int j = i - 1;
            while (j >= 0 && cuts[j] > value)
            {
                cuts[j + 1] = cuts[j];
                j--;
            }
            cuts[j + 1] = value;
        }

        float radiusSquared = radius * radius;
        for (int i = 0; i < cutCount - 1; i++)
        {
            float intervalStart = cuts[i];
            float intervalEnd = cuts[i + 1];
            float midpoint = (intervalStart + intervalEnd) * 0.5f;

            GetAxisDistance(start.X, delta.X, minX, maxX, midpoint,
                out float ax, out float bx);
            GetAxisDistance(start.Y, delta.Y, minY, maxY, midpoint,
                out float ay, out float by);
            GetAxisDistance(start.Z, delta.Z, minZ, maxZ, midpoint,
                out float az, out float bz);

            float denominator = bx * bx + by * by + bz * bz;
            float closestT = intervalStart;
            if (denominator > 1e-12f)
            {
                float stationaryT = -(ax * bx + ay * by + az * bz) / denominator;
                closestT = Math.Clamp(stationaryT, intervalStart, intervalEnd);
            }

            Vector3 closest = start + delta * closestT;
            if (PointAabbDistanceSquared(
                    closest, minX, minY, minZ, maxX, maxY, maxZ) <= radiusSquared + 1e-4f)
                return true;
        }

        return false;
    }

    private static void AddCut(
        float start, float delta, float min, float max,
        Span<float> cuts, ref int count)
    {
        if (MathF.Abs(delta) < 1e-12f)
            return;

        float first = (min - start) / delta;
        if (first > 0f && first < 1f)
            cuts[count++] = first;

        float second = (max - start) / delta;
        if (second > 0f && second < 1f)
            cuts[count++] = second;
    }

    private static void GetAxisDistance(
        float start, float delta, float min, float max, float midpoint,
        out float offset, out float slope)
    {
        float value = start + delta * midpoint;
        if (value < min)
        {
            offset = start - min;
            slope = delta;
        }
        else if (value > max)
        {
            offset = start - max;
            slope = delta;
        }
        else
        {
            offset = 0f;
            slope = 0f;
        }
    }

    private static float DistanceToInterval(float value, float min, float max) =>
        value < min ? min - value : value > max ? value - max : 0f;

    private static float PointAabbDistanceSquared(
        Vector3 point,
        float minX, float minY, float minZ,
        float maxX, float maxY, float maxZ)
    {
        float dx = DistanceToInterval(point.X, minX, maxX);
        float dy = DistanceToInterval(point.Y, minY, maxY);
        float dz = DistanceToInterval(point.Z, minZ, maxZ);
        return dx * dx + dy * dy + dz * dz;
    }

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
