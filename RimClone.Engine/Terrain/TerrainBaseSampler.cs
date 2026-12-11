using System.Numerics;

namespace RimClone.Engine.Terrain;

internal static class TerrainBaseSampler
{
    public static void GenerateSmooth(TerrainWorldData world)
    {
        float width = world.WidthMeters;
        float depth = world.DepthMeters;

        // Large landforms are placed relative to the map dimensions, so the
        // same generator keeps its proportions on different world sizes.
        float mesaX = width * 0.22f;
        float mesaZ = depth * 0.28f;
        float mesaRadiusX = width * 0.15f;
        float mesaRadiusZ = depth * 0.12f;

        float basinX = width * 0.76f;
        float basinZ = depth * 0.72f;
        float basinRadiusX = width * 0.16f;
        float basinRadiusZ = depth * 0.14f;

        // A deliberately placed central alpine massif is the main landmark.
        // Its crest follows a fixed, gently folded spine rather than scattered peaks.
        float mountainX = width * 0.5f;
        float mountainZ = depth * 0.5f;
        float mountainRadiusX = width * 0.16f;
        float mountainRadiusZ = depth * 0.13f;

        Parallel.For(0, world.RegionCountX * world.RegionCountZ, regionIndex =>
        {
            int regionX = regionIndex % world.RegionCountX;
            int regionZ = regionIndex / world.RegionCountX;
            Span<ushort> heights = world.GetRegion(regionX, regionZ).SurfaceHeightDm;

            for (int localZ = 0; localZ < TerrainWorldRegion.HeightSamplesPerAxis; localZ++)
            for (int localX = 0; localX < TerrainWorldRegion.HeightSamplesPerAxis; localX++)
            {
                int x = regionX * TerrainWorldRegion.SizeMeters +
                        localX * TerrainWorldRegion.HeightSampleSpacingMeters;
                int z = regionZ * TerrainWorldRegion.SizeMeters +
                        localZ * TerrainWorldRegion.HeightSampleSpacingMeters;
                if (x >= world.WidthMeters || z >= world.DepthMeters)
                    continue;

                // Warped continental shapes, rolling hills and fine erosion.
                float warpX = PerlinNoise(x * 0.0018f, z * 0.0018f, 71) * 52f;
                float warpZ = PerlinNoise((x + 311f) * 0.0018f, (z - 173f) * 0.0018f, 73) * 52f;

                float continental = PerlinNoise(x * 0.00135f, z * 0.00135f, 101);
                float uplift = PerlinNoise((x + warpX * 0.35f) * 0.0032f, (z + warpZ * 0.35f) * 0.0032f, 211);
                float ridgeNoise = PerlinNoise((x + warpX) * 0.0048f, (z + warpZ) * 0.0048f, 307);
                float ridge = Math.Max(0f, 1f - MathF.Abs(ridgeNoise) * 2f);
                float rolling = PerlinNoise((x + warpX * 0.25f) * 0.010f, (z + warpZ * 0.25f) * 0.010f, 401);
                float hills = PerlinNoise((x - warpZ * 0.12f) * 0.024f, (z + warpX * 0.12f) * 0.024f, 509);
                float detail = PerlinNoise(x * 0.052f, z * 0.052f, 607);

                // Drainage cuts branching valleys through the rolling terrain.
                float drainage = PerlinNoise(
                    (x + warpX * 1.25f) * 0.0041f,
                    (z + warpZ * 1.25f) * 0.0041f,
                    701);
                float channel = 1f - SmoothStep(0.015f, 0.18f, MathF.Abs(drainage));
                channel *= channel;

                float height =
                    37f +
                    continental * 8.5f +
                    uplift * 5.5f +
                    MathF.Pow(ridge, 2.3f) * 11f +
                    rolling * 3.5f +
                    hills * 1.6f +
                    detail * 0.45f -
                    channel * 8.5f;

                // Flat-topped mesa with several stepped escarpments.
                float mesaDx = (x - mesaX) / mesaRadiusX;
                float mesaDz = (z - mesaZ) / mesaRadiusZ;
                if (mesaDx * mesaDx + mesaDz * mesaDz < 1f)
                    height = ApplyMesa(
                        x, z, mesaX, mesaZ, mesaRadiusX, mesaRadiusZ,
                        height, rolling, hills + detail * 0.5f);

                // A deep basin with a high broken rim. Fractal broad noise
                // is evaluated only inside the basin, not for every map cell.
                float basinDx = (x - basinX) / basinRadiusX;
                float basinDz = (z - basinZ) / basinRadiusZ;
                if (basinDx * basinDx + basinDz * basinDz < 1f)
                {
                    float broad = FractalNoise(x, z, 0.00065f, 809);
                    height = ApplyRimmedBasin(
                        x, z, basinX, basinZ, basinRadiusX, basinRadiusZ,
                        height, broad, rolling, hills + detail * 0.5f);
                }

                // Alpine ridge belt: a broad elevated mass intersected by
                // sharp, warped ridgelines. Its peaks remain below the 50 m
                // source volume ceiling.
                float mountainDx = (x - mountainX) / mountainRadiusX;
                float mountainDz = (z - mountainZ) / mountainRadiusZ;
                float mountainDistance = MathF.Sqrt(
                    mountainDx * mountainDx + mountainDz * mountainDz);
                if (mountainDistance < 1f)
                {
                    float mountainMask = 1f - SmoothStep(0.18f, 1f, mountainDistance);
                    float ridgePeak = Math.Max(0f, 1f - MathF.Abs(ridgeNoise));

                    float spineX = x - mountainX;
                    float spineZ = z - mountainZ;
                    float spineCenter =
                        spineX * 0.27f +
                        MathF.Sin(spineX * 0.009f) * 18f;
                    float spineDistance = MathF.Abs(spineZ - spineCenter);
                    float spine = 1f - SmoothStep(8f, 86f, spineDistance);

                    float summitWest = 1f - SmoothStep(
                        0f, 160f,
                        MathF.Sqrt(
                            (x - (mountainX - 45f)) * (x - (mountainX - 45f)) +
                            (z - (mountainZ - 30f)) * (z - (mountainZ - 30f))));
                    float summitEast = 1f - SmoothStep(
                        0f, 125f,
                        MathF.Sqrt(
                            (x - (mountainX + 150f)) * (x - (mountainX + 150f)) +
                            (z - (mountainZ + 65f)) * (z - (mountainZ + 65f))));
                    float summitNorth = 1f - SmoothStep(
                        0f, 110f,
                        MathF.Sqrt(
                            (x - (mountainX - 170f)) * (x - (mountainX - 170f)) +
                            (z - (mountainZ + 130f)) * (z - (mountainZ + 130f))));

                    float mountainHeight =
                        53f +
                        mountainMask * 17f +
                        MathF.Pow(ridgePeak, 2.1f) * 3f +
                        spine * 10f +
                        summitWest * 12f +
                        summitEast * 9f +
                        summitNorth * 7f +
                        rolling * 1.1f +
                        hills * 0.6f;
                    height = Lerp(height, mountainHeight, mountainMask);
                }

                heights[localX + localZ * TerrainWorldRegion.HeightSamplesPerAxis] =
                    (ushort)Math.Clamp(
                        (int)MathF.Round(height * 10f),
                        10,
                        (int)((TerrainWorldData.WorldHeightMeters - 1f) * 10f));
            }
        });
    }

    public static float GetSurfaceHeightMeters(
        float worldX, float worldZ, Vector3 origin,
        float widthMeters, float depthMeters,
        TerrainWorldRegion[] regions, int regionCountX)
    {
        float sampleSpacing = TerrainWorldRegion.HeightSampleSpacingMeters;
        float mapX = Math.Clamp(worldX - origin.X, 0f, widthMeters) / sampleSpacing;
        float mapZ = Math.Clamp(worldZ - origin.Z, 0f, depthMeters) / sampleSpacing;

        int maxX = Math.Max(0, (int)MathF.Ceiling(widthMeters / sampleSpacing) - 1);
        int maxZ = Math.Max(0, (int)MathF.Ceiling(depthMeters / sampleSpacing) - 1);
        int x0 = Math.Clamp((int)MathF.Floor(mapX), 0, maxX);
        int z0 = Math.Clamp((int)MathF.Floor(mapZ), 0, maxZ);
        int x1 = Math.Min(x0 + 1, maxX);
        int z1 = Math.Min(z0 + 1, maxZ);
        float tx = mapX - x0;
        float tz = mapZ - z0;

        float h00 = GetHeightCell(x0, z0, regions, regionCountX);
        float h10 = GetHeightCell(x1, z0, regions, regionCountX);
        float h01 = GetHeightCell(x0, z1, regions, regionCountX);
        float h11 = GetHeightCell(x1, z1, regions, regionCountX);
        return Lerp(Lerp(h00, h10, tx), Lerp(h01, h11, tx), tz);
    }

    public static float GetDensity(
        int x, int y, int z, Vector3 origin,
        TerrainWorldRegion[] regions, int regionCountX,
        float widthMeters, float depthMeters)
    {
        Vector3 p = origin + new Vector3(x, y, z) * TerrainGrid.SampleSpacingMeters;
        float surface = GetSurfaceHeightMeters(
            p.X, p.Z, origin, widthMeters, depthMeters, regions, regionCountX);
        float density = surface - p.Y;

        // The regional height page stores large-scale form at 1 m spacing.
        // Add deterministic sub-metre relief only near the zero surface, so
        // the 20 cm density grid carries real geometric detail without a
        // second dense height atlas.
        if (MathF.Abs(density) < 0.65f)
            density += PerlinNoise(p.X * 0.8f, p.Z * 0.8f, 1207) * 0.12f;

        Vector3 local = new(p.X - origin.X, p.Y - origin.Y, p.Z - origin.Z);
        float centerX = widthMeters * 0.5f;
        float centerZ = depthMeters * 0.5f;
        float cliffX = local.X - centerX;
        float cliffZ = local.Z - centerZ;

        // A true 3D escarpment is added to the density field, not faked
        // through the height map. Its face is jagged and slightly meandering.
        float cliffSolid = float.NegativeInfinity;
        if (MathF.Abs(cliffX) < 62f && MathF.Abs(cliffZ) < 10f &&
            local.Y > 0f && local.Y < 49f)
        {
            float wallCenterZ = PerlinNoise(cliffX * 0.027f, 0.31f, 1501) * 1.8f;
            const float wallHalfLength = 58f;
            const float wallHalfDepth = 5.4f;
            float wallTop = 91f + PerlinNoise(cliffX * 0.025f, cliffZ * 0.06f, 1517) * 5f;

            float endDistance = wallHalfLength - MathF.Abs(cliffX);
            float faceDistance = wallHalfDepth - MathF.Abs(cliffZ - wallCenterZ);
            float verticalDistance = MathF.Min(local.Y - 3f, wallTop - local.Y);
            cliffSolid = MathF.Min(endDistance, MathF.Min(faceDistance, verticalDistance));
        }

        // Fixed cave topology: a through-gallery, three connected levels,
        // side chambers and a chimney to the summit. It is intentionally not random.
        float tunnel = GetHighlandCaveInterior(local, centerX, centerZ);

        float solidDensity = MathF.Max(density, cliffSolid);
        return MathF.Min(solidDensity, -tunnel);
    }

    private static float GetHighlandCaveInterior(Vector3 point, float centerX, float centerZ)
    {
        float dx = point.X - centerX;
        float dz = point.Z - centerZ;
        float cave = float.NegativeInfinity;

        // Lower through-gallery follows a fixed S-shaped route from one flank
        // of the massif to the other, passing through the central lower hall.
        if (MathF.Abs(dz) < 26f && point.Y > 22f && point.Y < 52f &&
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
            point.Y > 70f && point.Y < 99f)
        {
            cave = MathF.Max(cave, CapsuleInterior(
                point, new Vector3(centerX - 92f, 80f, centerZ),
                new Vector3(centerX - 35f, 85f, centerZ + 5f), 3.8f));
            cave = MathF.Max(cave, CapsuleInterior(
                point, new Vector3(centerX - 35f, 85f, centerZ + 5f),
                new Vector3(centerX + 34f, 82f, centerZ - 4f), 3.8f));
            cave = MathF.Max(cave, CapsuleInterior(
                point, new Vector3(centerX + 34f, 82f, centerZ - 4f),
                new Vector3(centerX + 92f, 78f, centerZ + 1f), 3.8f));
            cave = MathF.Max(cave, EllipsoidInterior(
                point, new Vector3(centerX, 84f, centerZ),
                new Vector3(18f, 9f, 15f)));
        }

        if (MathF.Abs(dx) < 48f && MathF.Abs(dz) < 30f &&
            point.Y > 34f && point.Y < 100f)
        {
            cave = MathF.Max(cave, CapsuleInterior(
                point, new Vector3(centerX - 26f, 40f, centerZ - 2f),
                new Vector3(centerX - 18f, 63f, centerZ - 1f), 4.6f));
            cave = MathF.Max(cave, CapsuleInterior(
                point, new Vector3(centerX + 38f, 43f, centerZ + 5f),
                new Vector3(centerX + 30f, 82f, centerZ + 1f), 3.8f));
            // The chimney runs above the summit, leaving a natural skylight.
            cave = MathF.Max(cave, CapsuleInterior(
                point, new Vector3(centerX + 1f, 82f, centerZ),
                new Vector3(centerX + 8f, 106f, centerZ + 4f), 3.8f));
        }

        return cave;
    }

    public static ushort GetMaterialId(
        int x, int y, int z, Vector3 origin,
        TerrainWorldRegion[] regions, int regionCountX,
        float widthMeters, float depthMeters)
    {
        Vector3 p = origin + new Vector3(x, y, z) * TerrainGrid.SampleSpacingMeters;
        float localX = p.X - origin.X;
        float localY = p.Y - origin.Y;
        float localZ = p.Z - origin.Z;
        float centerX = widthMeters * 0.5f;
        float centerZ = depthMeters * 0.5f;
        float surface = GetSurfaceHeightMeters(
            p.X, p.Z, origin, widthMeters, depthMeters, regions, regionCountX);

        bool insideBand =
            MathF.Abs(localX - centerX) <= 40f &&
            MathF.Abs(localZ - centerZ) <= 32f;

        if (insideBand && localY >= 8f && localY < 10f && surface >= 10f)
            return 2;
        if (insideBand && localY >= 26f && localY < 29f && surface >= 29f)
            return 3;
        return 1;
    }

    private static float GetHeightCell(int x, int z, TerrainWorldRegion[] regions, int regionCountX)
    {
        int regionX = x / TerrainWorldRegion.HeightSamplesPerAxis;
        int regionZ = z / TerrainWorldRegion.HeightSamplesPerAxis;
        int localX = x - regionX * TerrainWorldRegion.HeightSamplesPerAxis;
        int localZ = z - regionZ * TerrainWorldRegion.HeightSamplesPerAxis;
        return regions[regionX + regionZ * regionCountX].GetSurfaceHeightDm(localX, localZ) * 0.1f;
    }

    private static float ApplyMesa(
        int x, int z, float centerX, float centerZ, float radiusX, float radiusZ,
        float current, float medium, float fine)
    {
        float dx = (x - centerX) / radiusX;
        float dz = (z - centerZ) / radiusZ;
        float distance = MathF.Sqrt(dx * dx + dz * dz);
        if (distance >= 1f)
            return current;

        float top = 73f + medium * 2f + fine;
        if (distance <= 0.62f) return top;
        if (distance <= 0.76f) return Lerp(top, 24f, (distance - 0.62f) / 0.14f);
        if (distance <= 0.88f) return Lerp(24f, 13f, (distance - 0.76f) / 0.12f);
        return Lerp(13f, current, (distance - 0.88f) / 0.12f);
    }

    private static float ApplyRimmedBasin(
        int x, int z, float centerX, float centerZ, float radiusX, float radiusZ,
        float current, float broad, float medium, float fine)
    {
        float dx = (x - centerX) / radiusX;
        float dz = (z - centerZ) / radiusZ;
        float distance = MathF.Sqrt(dx * dx + dz * dz);
        if (distance >= 1f) return current;
        if (distance <= 0.52f) return 6f + broad * 2.5f + medium * 1.5f + fine;
        if (distance <= 0.70f) return Lerp(7f, 70f, (distance - 0.52f) / 0.18f);
        if (distance <= 0.80f) return Lerp(70f, 58f, (distance - 0.70f) / 0.10f);
        if (distance <= 0.92f) return Lerp(58f, 18f, (distance - 0.80f) / 0.12f);
        return Lerp(18f, current, (distance - 0.92f) / 0.08f);
    }

    private static float FractalNoise(float x, float y, float baseFrequency, int seed)
    {
        float total = 0f, amplitude = 1f, amplitudeSum = 0f, frequency = baseFrequency;
        for (int octave = 0; octave < 3; octave++)
        {
            total += PerlinNoise(x * frequency, y * frequency, seed + octave * 1013) * amplitude;
            amplitudeSum += amplitude;
            amplitude *= 0.5f;
            frequency *= 2f;
        }
        return total / amplitudeSum;
    }

    private static float PerlinNoise(float x, float y, int seed)
    {
        int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
        float tx = x - x0, ty = y - y0;
        float u = Fade(tx), v = Fade(ty);
        float n00 = GradientDot(x0, y0, tx, ty, seed);
        float n10 = GradientDot(x0 + 1, y0, tx - 1f, ty, seed);
        float n01 = GradientDot(x0, y0 + 1, tx, ty - 1f, seed);
        float n11 = GradientDot(x0 + 1, y0 + 1, tx - 1f, ty - 1f, seed);
        return Math.Clamp(Lerp(Lerp(n00, n10, u), Lerp(n01, n11, u), v) * 1.41421356f, -1f, 1f);
    }

    private static float GradientDot(int x, int y, float dx, float dy, int seed)
    {
        int gradient = HashGradient(x, y, seed) & 7;
        const float diagonal = 0.70710678f;
        return gradient switch
        {
            0 => dx,
            1 => -dx,
            2 => dy,
            3 => -dy,
            4 => (dx + dy) * diagonal,
            5 => (-dx + dy) * diagonal,
            6 => (dx - dy) * diagonal,
            _ => (-dx - dy) * diagonal
        };
    }

    private static int HashGradient(int x, int y, int seed)
    {
        int hash = unchecked(x * 374761393 ^ y * 668265263 ^ seed * 1442695041);
        hash = unchecked((hash ^ (hash >> 13)) * 1274126177);
        return hash ^ (hash >> 16);
    }

    private static int TunnelLateralOffset(float t, float sway) =>
        (int)MathF.Round(MathF.Sin(t * MathF.Tau * 2f) * sway +
                         MathF.Sin(t * MathF.Tau * 5f) * sway * 0.2f);

    private static float BoxInterior(Vector3 point, Vector3 center, Vector3 halfExtents)
    {
        Vector3 q = halfExtents - Vector3.Abs(point - center);
        return MathF.Min(q.X, MathF.Min(q.Y, q.Z));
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

    private static float SmoothStep(float edge0, float edge1, float value)
    {
        float t = Math.Clamp((value - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float Fade(float t) =>
        t * t * t * (t * (t * 6f - 15f) + 10f);

    private static float Lerp(float a, float b, float amount) =>
        a + (b - a) * amount;
}
