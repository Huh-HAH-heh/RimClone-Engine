namespace RimClone.Engine.Terrain;

/// <summary>
/// Pure base solid-distance term of the global SDF. It is evaluated per XYZ
/// query and is never stored as a separate heightmap or surface data set.
/// </summary>
internal static class TerrainLandform
{
    internal static float EvaluateBaseSolidDistance(
        float x,
        float y,
        float z,
        float width,
        float depth) =>
        EvaluateBaseHeight(x, z, width, depth) - y;

    internal static float EvaluateBaseHeight(
        float x,
        float z,
        float width,
        float depth)
    {
        float mesaX = width * 0.22f;
        float mesaZ = depth * 0.28f;
        float mesaRadiusX = width * 0.15f;
        float mesaRadiusZ = depth * 0.12f;
        float basinX = width * 0.76f;
        float basinZ = depth * 0.72f;
        float basinRadiusX = width * 0.16f;
        float basinRadiusZ = depth * 0.14f;
        float mountainX = width * 0.5f;
        float mountainZ = depth * 0.5f;
        float mountainRadiusX = width * 0.13f;
        float mountainRadiusZ = depth * 0.105f;

        // Warped continental shapes, rolling hills and fine erosion.
        float warpX = TerrainNoise.PerlinNoise(x * 0.0018f, z * 0.0018f, 71) * 52f;
        float warpZ = TerrainNoise.PerlinNoise((x + 311f) * 0.0018f, (z - 173f) * 0.0018f, 73) * 52f;
         float continental = TerrainNoise.PerlinNoise(x * 0.00135f, z * 0.00135f, 101);
        float uplift = TerrainNoise.PerlinNoise((x + warpX * 0.35f) * 0.0032f, (z + warpZ * 0.35f) * 0.0032f, 211);
        float ridgeNoise = TerrainNoise.PerlinNoise((x + warpX) * 0.0048f, (z + warpZ) * 0.0048f, 307);
        float ridge = Math.Max(0f, 1f - MathF.Abs(ridgeNoise) * 2f);
        float rolling = TerrainNoise.PerlinNoise((x + warpX * 0.25f) * 0.010f, (z + warpZ * 0.25f) * 0.010f, 401);
        float hills = TerrainNoise.PerlinNoise((x - warpZ * 0.12f) * 0.024f, (z + warpX * 0.12f) * 0.024f, 509);
        float detail = TerrainNoise.PerlinNoise(x * 0.052f, z * 0.052f, 607);
         // Drainage cuts branching valleys through the rolling terrain.
        float drainage = TerrainNoise.PerlinNoise(
            (x + warpX * 1.25f) * 0.0041f,
            (z + warpZ * 1.25f) * 0.0041f,
            701);
        float channel = 1f - TerrainNoise.SmoothStep(0.015f, 0.18f, MathF.Abs(drainage));
        channel *= channel;
         float floodplain = 1f - TerrainNoise.SmoothStep(
            0.045f, 0.23f, MathF.Abs(drainage));
         float height =
            37f +
            continental * 10.5f +
            uplift * 7f +
            MathF.Pow(ridge, 2.3f) * 13f +
            rolling * 4.2f +
            hills * 2.3f +
            detail * 0.8f -
            channel * 9.5f -
            floodplain * 1.8f;
         // A second broken mountain belt crosses the northern uplands.
        // Its warped crest creates several connected ridges rather than
        // a single circular hill or a uniform noise field.
        float rangeT = (x - width * 0.67f) / (width * 0.24f);
        if (MathF.Abs(rangeT) < 1.15f)
        {
            float crestZ =
                depth * (0.205f + rangeT * 0.12f) +
                MathF.Sin(rangeT * 5.5f) * 38f +
                warpZ * 0.28f;
            float ridgeDistance = MathF.Abs(z - crestZ);
            float rangeEnvelope =
                1f - TerrainNoise.SmoothStep(0.82f, 1.15f, MathF.Abs(rangeT));
            float rangeMask = 1f - TerrainNoise.SmoothStep(18f, 205f, ridgeDistance);
            float fractured = MathF.Abs(TerrainNoise.PerlinNoise(
                (x + warpX) * 0.008f,
                (z + warpZ) * 0.008f,
                907));
             height += rangeMask * rangeEnvelope *
                      (9f + fractured * 13f + ridge * 3.5f);
        }
         // A volcanic caldera adds a ring-shaped massif and a lower
        // crater floor to the south-western lowlands.
        float volcanoDx = (x - width * 0.16f) / 220f;
        float volcanoDz = (z - depth * 0.74f) / 185f;
        float volcanoDistance = MathF.Sqrt(
            volcanoDx * volcanoDx + volcanoDz * volcanoDz);
        if (volcanoDistance < 1.3f)
        {
            float coneMask = 1f - TerrainNoise.SmoothStep(0.12f, 1.3f, volcanoDistance);
            float rimMask = 1f - TerrainNoise.SmoothStep(0.78f, 1.08f, volcanoDistance);
            float craterMask = 1f - TerrainNoise.SmoothStep(0.08f, 0.38f, volcanoDistance);
            float volcanicNoise = TerrainNoise.FractalNoise(x, z, 0.0032f, 1301);
             height += coneMask * (10f + volcanicNoise * 5f) +
                      rimMask * 8f -
                      craterMask * 10f;
        }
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
            float broad = TerrainNoise.FractalNoise(x, z, 0.00065f, 809);
            height = ApplyRimmedBasin(
                x, z, basinX, basinZ, basinRadiusX, basinRadiusZ,
                height, broad, rolling, hills + detail * 0.5f);
        }
         // Central alpine massif: a high shoulder, a folded main crest
        // and three deliberately placed summits shape the skyline.
        float mountainDx = (x - mountainX) / mountainRadiusX;
        float mountainDz = (z - mountainZ) / mountainRadiusZ;
        float mountainDistance = MathF.Sqrt(
            mountainDx * mountainDx + mountainDz * mountainDz);
        if (mountainDistance < 1f)
        {
            float mountainMask = 1f - TerrainNoise.SmoothStep(0.18f, 1f, mountainDistance);
            float ridgePeak = Math.Max(0f, 1f - MathF.Abs(ridgeNoise));
             float spineX = x - mountainX;
            float spineZ = z - mountainZ;
            float spineCenter =
                spineX * 0.27f +
                MathF.Sin(spineX * 0.009f) * 18f;
            float spineDistance = MathF.Abs(spineZ - spineCenter);
            float spine = 1f - TerrainNoise.SmoothStep(8f, 86f, spineDistance);
             float summitWest = 1f - TerrainNoise.SmoothStep(
                0f, 160f,
                MathF.Sqrt(
                    (x - (mountainX - 45f)) * (x - (mountainX - 45f)) +
                    (z - (mountainZ - 30f)) * (z - (mountainZ - 30f))));
            float summitEast = 1f - TerrainNoise.SmoothStep(
                0f, 125f,
                MathF.Sqrt(
                    (x - (mountainX + 150f)) * (x - (mountainX + 150f)) +
                    (z - (mountainZ + 65f)) * (z - (mountainZ + 65f))));
            float summitNorth = 1f - TerrainNoise.SmoothStep(
                0f, 110f,
                MathF.Sqrt(
                    (x - (mountainX - 170f)) * (x - (mountainX - 170f)) +
                    (z - (mountainZ + 130f)) * (z - (mountainZ + 130f))));
             // A narrow, fractured crown gives the massif one readable
            // landmark peak instead of a broad, rounded plateau.
            float crownDistance = MathF.Sqrt(
                ((spineX - 28f) / 82f) * ((spineX - 28f) / 82f) +
                ((spineZ + 16f) / 68f) * ((spineZ + 16f) / 68f));
            float crown = 1f - TerrainNoise.SmoothStep(0.04f, 1.12f, crownDistance);
            float crownBreakup = MathF.Abs(TerrainNoise.PerlinNoise(
                (x + warpX) * 0.018f,
                (z + warpZ) * 0.018f,
                1601));
             float mountainHeight =
                52f +
                mountainMask * 15f +
                MathF.Pow(ridgePeak, 2.1f) * 2.5f +
                spine * 9f +
                summitWest * 10f +
                summitEast * 7f +
                summitNorth * 5f +
                rolling * 1.1f +
                hills * 0.6f +
                crown * (10f + crownBreakup * 4f);
            height = TerrainNoise.Lerp(height, mountainHeight, mountainMask);
        }

        return Math.Clamp(height, 1f, TerrainWorldData.WorldHeightMeters - 1f);
    }

    private static float ApplyMesa(
        float x, float z, float centerX, float centerZ, float radiusX, float radiusZ,
        float current, float medium, float fine)
    {
        float dx = (x - centerX) / radiusX;
        float dz = (z - centerZ) / radiusZ;
        float distance = MathF.Sqrt(dx * dx + dz * dz);
        if (distance >= 1f)
            return current;

        float top = 73f + medium * 2f + fine;
        if (distance <= 0.62f) return top;
        if (distance <= 0.76f) return TerrainNoise.Lerp(top, 24f, (distance - 0.62f) / 0.14f);
        if (distance <= 0.88f) return TerrainNoise.Lerp(24f, 13f, (distance - 0.76f) / 0.12f);
        return TerrainNoise.Lerp(13f, current, (distance - 0.88f) / 0.12f);
    }

    private static float ApplyRimmedBasin(
        float x, float z, float centerX, float centerZ, float radiusX, float radiusZ,
        float current, float broad, float medium, float fine)
    {
        float dx = (x - centerX) / radiusX;
        float dz = (z - centerZ) / radiusZ;
        float distance = MathF.Sqrt(dx * dx + dz * dz);
        if (distance >= 1f) return current;
        if (distance <= 0.52f) return 6f + broad * 2.5f + medium * 1.5f + fine;
        if (distance <= 0.70f) return TerrainNoise.Lerp(7f, 70f, (distance - 0.52f) / 0.18f);
        if (distance <= 0.80f) return TerrainNoise.Lerp(70f, 58f, (distance - 0.70f) / 0.10f);
        if (distance <= 0.92f) return TerrainNoise.Lerp(58f, 18f, (distance - 0.80f) / 0.12f);
        return TerrainNoise.Lerp(18f, current, (distance - 0.92f) / 0.08f);
    }
}
