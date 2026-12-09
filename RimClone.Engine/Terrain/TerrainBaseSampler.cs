using System.Numerics;

namespace RimClone.Engine.Terrain;

internal static class TerrainBaseSampler
{
    public static void GenerateSmooth(TerrainWorldData world)
    {
        int width = (int)world.WidthMeters;
        int depth = (int)world.DepthMeters;
        int centerX = width / 2;
        int centerZ = depth / 2;
        int rampDistance = Math.Max(1, depth / 12);
        float canyonSpacing = rampDistance * 2f;
        float[] canyonFloorZ = new float[width];

        for (int x = 0; x < width; x++)
        {
            float dx = x - centerX;
            canyonFloorZ[x] =
                centerZ +
                MathF.Sin(dx * 0.010f) * 13f +
                MathF.Sin(dx * 0.0035f) * 28f +
                MathF.Sin(dx * 0.032f) * 3f +
                FractalNoise(x, centerZ, 0.0025f, 17) * 30f +
                FractalNoise(x, centerZ, 0.009f, 43) * 11f;
        }

        Parallel.For(0, world.RegionCountX * world.RegionCountZ, regionIndex =>
        {
            int regionX = regionIndex % world.RegionCountX;
            int regionZ = regionIndex / world.RegionCountX;
            Span<ushort> heights = world.GetRegion(regionX, regionZ).SurfaceHeightDm;

            for (int localZ = 0; localZ < TerrainWorldRegion.SizeMeters; localZ++)
            for (int localX = 0; localX < TerrainWorldRegion.SizeMeters; localX++)
            {
                int x = regionX * TerrainWorldRegion.SizeMeters + localX;
                int z = regionZ * TerrainWorldRegion.SizeMeters + localZ;
                if (x >= width || z >= depth)
                    continue;

                float broad = FractalNoise(x, z, 0.0028f, 101);
                float medium = FractalNoise(x, z, 0.0085f, 211);
                float fine = PerlinNoise(x * 0.032f, z * 0.032f, 307);
                float warped = z - canyonFloorZ[x] + broad * 15f + medium * 6f;
                float nearest = MathF.Round(warped / canyonSpacing) * canyonSpacing;
                float distance = MathF.Abs(warped - nearest);
                float floorWidth = rampDistance * 0.22f;
                float cliffEnd = rampDistance * 0.36f;
                float height;

                if (distance < floorWidth)
                    height = 2f + distance / floorWidth * 3f;
                else if (distance < cliffEnd)
                    height = Lerp(5f, 38f, (distance - floorWidth) / (cliffEnd - floorWidth));
                else
                    height = Lerp(38f, 48f, Math.Clamp((distance - cliffEnd) / (rampDistance - cliffEnd), 0f, 1f));

                height += broad * 2.5f + medium * 2f + fine * 1.2f;
                height = ApplyMesa(x, z, centerX, centerZ, 74f, 56f, height, medium, fine);
                height = ApplyRimmedBasin(
                    x, z, centerX - 160f, centerZ + 100f, 40f, 29f,
                    height, broad, medium, fine);

                heights[localX + localZ * TerrainWorldRegion.SizeMeters] =
                    (ushort)Math.Clamp((int)MathF.Round(height * 10f), 1, 500);
            }
        });
    }

    public static float GetSurfaceHeightMeters(
        float worldX, float worldZ, Vector3 origin,
        float widthMeters, float depthMeters,
        TerrainWorldRegion[] regions, int regionCountX)
    {
        float mapX = Math.Clamp(worldX - origin.X, 0f, widthMeters);
        float mapZ = Math.Clamp(worldZ - origin.Z, 0f, depthMeters);

        int maxX = Math.Max(0, (int)widthMeters - 1);
        int maxZ = Math.Max(0, (int)depthMeters - 1);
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

        return MathF.Min(density, -tunnel);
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
        int regionX = x / TerrainWorldRegion.SizeMeters;
        int regionZ = z / TerrainWorldRegion.SizeMeters;
        int localX = x - regionX * TerrainWorldRegion.SizeMeters;
        int localZ = z - regionZ * TerrainWorldRegion.SizeMeters;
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

    private static float Fade(float t) =>
        t * t * t * (t * (t * 6f - 15f) + 10f);

    private static float Lerp(float a, float b, float amount) =>
        a + (b - a) * amount;
}
