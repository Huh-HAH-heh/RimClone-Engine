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

        float mountainX = width * 0.72f;
        float mountainZ = depth * 0.28f;
        float mountainRadiusX = width * 0.24f;
        float mountainRadiusZ = depth * 0.15f;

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
                    25f +
                    continental * 7.2f +
                    uplift * 4.3f +
                    MathF.Pow(ridge, 2.3f) * 9.5f +
                    rolling * 3.3f +
                    hills * 1.5f +
                    detail * 0.45f -
                    channel * 6f;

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
                    float mountainMask = 1f - SmoothStep(0.28f, 1f, mountainDistance);
                    float ridgePeak = Math.Max(0f, 1f - MathF.Abs(ridgeNoise));
                    float mountainHeight =
                        31f +
                        MathF.Pow(ridgePeak, 2.1f) * 14f +
                        rolling * 1.5f +
                        hills * 0.8f;
                    height = Lerp(height, mountainHeight, mountainMask);
                }

                heights[localX + localZ * TerrainWorldRegion.HeightSamplesPerAxis] =
                    (ushort)Math.Clamp((int)MathF.Round(height * 10f), 10, 495);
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
            float wallHalfLength = 58f + PerlinNoise(cliffX * 0.018f, 2.17f, 1507) * 1.6f;
            float wallHalfDepth = 5.4f + PerlinNoise(cliffX * 0.035f, 3.71f, 1511) * 0.75f;
            float wallTop = 43f + PerlinNoise(cliffX * 0.025f, cliffZ * 0.06f, 1517) * 2.8f;

            float endDistance = wallHalfLength - MathF.Abs(cliffX);
            float faceDistance = wallHalfDepth - MathF.Abs(cliffZ - wallCenterZ);
            float verticalDistance = MathF.Min(local.Y - 3f, wallTop - local.Y);
            cliffSolid = MathF.Min(endDistance, MathF.Min(faceDistance, verticalDistance));
        }

        float tunnel = float.NegativeInfinity;

        int lowerIndex = Math.Clamp((int)MathF.Round((local.X - (centerX - 76f)) / 4f), 0, 38);
        float lowerT = lowerIndex / 38f;
        int lowerCenterX = (int)centerX - 76 + lowerIndex * 4;
        int lowerCenterZ = (int)centerZ + TunnelLateralOffset(lowerT, 5f);
        int lowerFloorOffset = (int)MathF.Round(
            MathF.Sin(lowerT * MathF.Tau * 1.5f + 19f * 0.001f) * 0.6f);
        float lowerSurface = GetSurfaceHeightMeters(
            origin.X + Math.Clamp(lowerCenterX, 0, (int)widthMeters - 1),
            origin.Z + Math.Clamp(lowerCenterZ, 0, (int)depthMeters - 1),
            origin, widthMeters, depthMeters, regions, regionCountX);
        int lowerTerrainFloor = Math.Max(1, (int)MathF.Floor(lowerSurface) - 1);
        float lowerFloor = Math.Max(1, Math.Min(14 + lowerFloorOffset, lowerTerrainFloor));
        int lowerWidth = lowerIndex % 9 == 4 ? 12 : 8;
        int lowerDepth = lowerIndex % 13 == 7 ? 12 : 8;
        int lowerHeight = lowerIndex % 11 == 5 ? 6 : 5;

        tunnel = MathF.Max(tunnel, BoxInterior(
            local,
            new Vector3(lowerCenterX, lowerFloor + lowerHeight * 0.5f, lowerCenterZ),
            new Vector3(lowerWidth * 0.5f, lowerHeight * 0.5f, lowerDepth * 0.5f)));

        tunnel = MathF.Max(tunnel, BoxInterior(
            local, new Vector3(centerX, 16f, centerZ),
            new Vector3(10f, 4f, 10f)));

        for (int i = 0; i < 4; i++)
        {
            tunnel = MathF.Max(tunnel, BoxInterior(
                local,
                new Vector3(centerX - 8f + i * 4f, 19f + i * 2f, centerZ - 4f + i * 4f),
                new Vector3(4f, 3f, 4f)));
        }

        int upperIndex = Math.Clamp((int)MathF.Round((local.Z - (centerZ - 16f)) / 4f), 0, 8);
        float upperT = upperIndex / 8f;
        int upperCenterX = (int)centerX + TunnelLateralOffset(upperT, 3f);
        int upperCenterZ = (int)centerZ - 16 + upperIndex * 4;
        int upperFloorOffset = (int)MathF.Round(
            MathF.Sin(upperT * MathF.Tau * 1.5f + 37f * 0.001f) * 0.6f);
        float upperSurface = GetSurfaceHeightMeters(
            origin.X + Math.Clamp(upperCenterX, 0, (int)widthMeters - 1),
            origin.Z + Math.Clamp(upperCenterZ, 0, (int)depthMeters - 1),
            origin, widthMeters, depthMeters, regions, regionCountX);
        int upperTerrainFloor = Math.Max(1, (int)MathF.Floor(upperSurface) - 1);
        float upperFloor = Math.Max(1, Math.Min(26 + upperFloorOffset, upperTerrainFloor));
        int upperWidth = upperIndex % 9 == 4 ? 12 : 8;
        int upperDepth = upperIndex % 13 == 7 ? 12 : 8;
        int upperHeight = upperIndex % 11 == 5 ? 6 : 5;

        tunnel = MathF.Max(tunnel, BoxInterior(
            local,
            new Vector3(upperCenterX, upperFloor + upperHeight * 0.5f, upperCenterZ),
            new Vector3(upperWidth * 0.5f, upperHeight * 0.5f, upperDepth * 0.5f)));
        tunnel = MathF.Max(tunnel, BoxInterior(
            local, new Vector3(centerX, 28f, centerZ),
            new Vector3(10f, 4f, 10f)));

        // Two cave levels cut through the vertical escarpment. Each SDF
        // primitive is evaluated only inside its own bounds to keep the
        // 20 cm section sampler cheap.
        if (MathF.Abs(cliffX) < 50f && MathF.Abs(cliffZ) < 4f &&
            local.Y > 11f && local.Y < 21f)
        {
            tunnel = MathF.Max(tunnel, CapsuleInterior(
                local,
                new Vector3(centerX - 47f, 15f, centerZ + 0.2f),
                new Vector3(centerX + 47f, 17f, centerZ - 0.7f),
                2.35f));
        }

        if (MathF.Abs(cliffX + 31f) < 7f && MathF.Abs(cliffZ - 1.2f) < 6.6f &&
            MathF.Abs(local.Y - 15.5f) < 5.2f)
            tunnel = MathF.Max(tunnel, EllipsoidInterior(
                local, new Vector3(centerX - 31f, 15.5f, centerZ + 1.2f),
                new Vector3(7f, 5.2f, 6.6f)));

        if (MathF.Abs(cliffX + 2f) < 9f && MathF.Abs(cliffZ - 0.2f) < 6.8f &&
            MathF.Abs(local.Y - 17.5f) < 6.2f)
            tunnel = MathF.Max(tunnel, EllipsoidInterior(
                local, new Vector3(centerX - 2f, 17.5f, centerZ + 0.2f),
                new Vector3(9f, 6.2f, 6.8f)));

        if (MathF.Abs(cliffX - 30f) < 7.5f && MathF.Abs(cliffZ - 1.1f) < 6.4f &&
            MathF.Abs(local.Y - 16.5f) < 5.4f)
            tunnel = MathF.Max(tunnel, EllipsoidInterior(
                local, new Vector3(centerX + 30f, 16.5f, centerZ + 1.1f),
                new Vector3(7.5f, 5.4f, 6.4f)));

        if (MathF.Abs(cliffX) < 40f && MathF.Abs(cliffZ) < 3f &&
            local.Y > 27f && local.Y < 37f)
            tunnel = MathF.Max(tunnel, CapsuleInterior(
                local,
                new Vector3(centerX - 37f, 31f, centerZ - 0.5f),
                new Vector3(centerX + 38f, 33f, centerZ + 0.4f),
                2.1f));

        if (MathF.Abs(cliffX + 25f) < 5.8f && MathF.Abs(cliffZ - 1.2f) < 5.9f &&
            MathF.Abs(local.Y - 30.5f) < 4.3f)
            tunnel = MathF.Max(tunnel, EllipsoidInterior(
                local, new Vector3(centerX - 25f, 30.5f, centerZ + 1.2f),
                new Vector3(5.8f, 4.3f, 5.9f)));

        if (MathF.Abs(cliffX - 8f) < 7.2f && MathF.Abs(cliffZ - 0.6f) < 6.2f &&
            MathF.Abs(local.Y - 33f) < 5f)
            tunnel = MathF.Max(tunnel, EllipsoidInterior(
                local, new Vector3(centerX + 8f, 33f, centerZ + 0.6f),
                new Vector3(7.2f, 5f, 6.2f)));

        if (MathF.Abs(cliffX - 32f) < 5.5f && MathF.Abs(cliffZ - 1f) < 5.8f &&
            MathF.Abs(local.Y - 31.5f) < 4.4f)
            tunnel = MathF.Max(tunnel, EllipsoidInterior(
                local, new Vector3(centerX + 32f, 31.5f, centerZ + 1f),
                new Vector3(5.5f, 4.4f, 5.8f)));

        // A vertical shaft, a lower side branch and a submerged chamber.
        if (MathF.Abs(cliffX - 6f) < 5f && MathF.Abs(cliffZ + 1.25f) < 4f &&
            local.Y > 14f && local.Y < 34f)
            tunnel = MathF.Max(tunnel, CapsuleInterior(
                local,
                new Vector3(centerX + 4f, 17f, centerZ - 1f),
                new Vector3(centerX + 8f, 31f, centerZ - 1.5f),
                2.6f));

        if (MathF.Abs(cliffX + 16.5f) < 20f && MathF.Abs(cliffZ + 1.9f) < 4f &&
            local.Y > 6f && local.Y < 16f)
            tunnel = MathF.Max(tunnel, CapsuleInterior(
                local,
                new Vector3(centerX - 8f, 13f, centerZ - 1f),
                new Vector3(centerX - 25f, 9f, centerZ - 2.8f),
                2.1f));

        if (MathF.Abs(cliffX + 28f) < 6.5f && MathF.Abs(cliffZ + 2.5f) < 4.8f &&
            MathF.Abs(local.Y - 9f) < 3.8f)
            tunnel = MathF.Max(tunnel, EllipsoidInterior(
                local, new Vector3(centerX - 28f, 9f, centerZ - 2.5f),
                new Vector3(6.5f, 3.8f, 4.8f)));

        float solidDensity = MathF.Max(density, cliffSolid);
        return MathF.Min(solidDensity, -tunnel);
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

        float top = 43f + medium * 1.5f + fine;
        if (distance <= 0.62f) return top;
        if (distance <= 0.76f) return Lerp(top, 12f, (distance - 0.62f) / 0.14f);
        if (distance <= 0.88f) return Lerp(12f, 7f, (distance - 0.76f) / 0.12f);
        return Lerp(7f, current, (distance - 0.88f) / 0.12f);
    }

    private static float ApplyRimmedBasin(
        int x, int z, float centerX, float centerZ, float radiusX, float radiusZ,
        float current, float broad, float medium, float fine)
    {
        float dx = (x - centerX) / radiusX;
        float dz = (z - centerZ) / radiusZ;
        float distance = MathF.Sqrt(dx * dx + dz * dz);
        if (distance >= 1f) return current;
        if (distance <= 0.52f) return 4f + broad * 1.5f + medium + fine;
        if (distance <= 0.70f) return Lerp(5f, 40f, (distance - 0.52f) / 0.18f);
        if (distance <= 0.80f) return Lerp(40f, 34f, (distance - 0.70f) / 0.10f);
        if (distance <= 0.92f) return Lerp(34f, 11f, (distance - 0.80f) / 0.12f);
        return Lerp(11f, current, (distance - 0.92f) / 0.08f);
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
