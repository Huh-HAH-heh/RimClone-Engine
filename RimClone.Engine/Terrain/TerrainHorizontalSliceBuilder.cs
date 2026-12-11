using System.Numerics;

namespace RimClone.Engine.Terrain;

/// <summary>
/// Builds a world-wide horizontal occupancy slice from the authoritative 3D
/// density field. The output is a flat triangle surface in world XZ space.
/// </summary>
internal static class TerrainHorizontalSliceBuilder
{
    public const int WorldStepMeters = 6;
    private const float DensityEpsilon = 0.00001f;

    private readonly record struct SliceSample(Vector3 Position, float Density);

    public static TerrainSurfacePacket Build(
        TerrainWorldData world,
        float requestedHeightMeters,
        int stepMeters = WorldStepMeters)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (stepMeters <= 0)
            throw new ArgumentOutOfRangeException(nameof(stepMeters));

        int sampleStride = (int)MathF.Round(stepMeters / TerrainGrid.SampleSpacingMeters);
        if (sampleStride <= 0 ||
            MathF.Abs(sampleStride * TerrainGrid.SampleSpacingMeters - stepMeters) > DensityEpsilon)
            throw new ArgumentOutOfRangeException(nameof(stepMeters));

        long sourceVersion = world.Version;
        float height = Math.Clamp(requestedHeightMeters, 0f, TerrainWorldData.WorldHeightMeters);
        int sampleY = Math.Clamp(
            (int)MathF.Round(height / TerrainGrid.SampleSpacingMeters),
            0,
            world.HeightSamples - 1);
        float planeY = sampleY * TerrainGrid.SampleSpacingMeters;

        int cellsX = (world.WidthCells + sampleStride - 1) / sampleStride;
        int cellsZ = (world.DepthCells + sampleStride - 1) / sampleStride;

        var positions = new List<Vector3>(65_536);
        var normals = new List<Vector3>(65_536);
        var indices = new List<uint>(65_536);
        var materials = new List<ushort>(32_768);
        var flags = new List<ushort>(32_768);

        for (int z = 0; z < cellsZ; z++)
        {
            int z0 = z * sampleStride;
            int z1 = Math.Min(z0 + sampleStride, world.DepthCells);
            float worldZ0 = world.OriginMeters.Z + z0 * TerrainGrid.SampleSpacingMeters;
            float worldZ1 = world.OriginMeters.Z + z1 * TerrainGrid.SampleSpacingMeters;

            for (int x = 0; x < cellsX; x++)
            {
                int x0 = x * sampleStride;
                int x1 = Math.Min(x0 + sampleStride, world.WidthCells);
                float worldX0 = world.OriginMeters.X + x0 * TerrainGrid.SampleSpacingMeters;
                float worldX1 = world.OriginMeters.X + x1 * TerrainGrid.SampleSpacingMeters;

                SliceSample p00 = Sample(world, x0, sampleY, z0, worldX0, planeY, worldZ0);
                SliceSample p10 = Sample(world, x1, sampleY, z0, worldX1, planeY, worldZ0);
                SliceSample p01 = Sample(world, x0, sampleY, z1, worldX0, planeY, worldZ1);
                SliceSample p11 = Sample(world, x1, sampleY, z1, worldX1, planeY, worldZ1);

                ClipTriangle(p00, p01, p10, world, sampleY,
                    (x0 + x1) >> 1, (z0 + z1) >> 1,
                    positions, normals, indices, materials, flags);

                ClipTriangle(p10, p01, p11, world, sampleY,
                    (x0 + x1) >> 1, (z0 + z1) >> 1,
                    positions, normals, indices, materials, flags);
            }
        }

        return new TerrainSurfacePacket(
            new TerrainChunkCoord(-2, -2, -2),
            positions.ToArray(),
            normals.ToArray(),
            indices.ToArray(),
            materials.ToArray(),
            flags.ToArray(),
            sourceVersion);
    }

    private static SliceSample Sample(
        TerrainWorldData world,
        int x,
        int y,
        int z,
        float worldX,
        float worldY,
        float worldZ) =>
        new(
            new Vector3(worldX, worldY, worldZ),
            world.GetDensity(x, y, z));

    private static void ClipTriangle(
        SliceSample a,
        SliceSample b,
        SliceSample c,
        TerrainWorldData world,
        int sampleY,
        int materialX,
        int materialZ,
        List<Vector3> positions,
        List<Vector3> normals,
        List<uint> indices,
        List<ushort> materials,
        List<ushort> flags)
    {
        Span<SliceSample> input = stackalloc SliceSample[3] { a, b, c };
        Span<SliceSample> polygon = stackalloc SliceSample[4];
        int count = 0;

        SliceSample previous = input[2];
        bool previousInside = previous.Density >= 0f;

        for (int i = 0; i < input.Length; i++)
        {
            SliceSample current = input[i];
            bool currentInside = current.Density >= 0f;

            if (currentInside != previousInside)
            {
                float denominator = previous.Density - current.Density;
                float t = MathF.Abs(denominator) <= DensityEpsilon
                    ? 0.5f
                    : previous.Density / denominator;

                AddUnique(
                    new SliceSample(
                        Vector3.Lerp(previous.Position, current.Position, t),
                        0f),
                    polygon,
                    ref count);
            }

            if (currentInside)
                AddUnique(current, polygon, ref count);

            previous = current;
            previousInside = currentInside;
        }

        if (count < 3)
            return;

        ushort materialId = world.GetMaterialId(materialX, sampleY, materialZ);
        if (materialId == 0)
            materialId = 1;

        for (int i = 1; i < count - 1; i++)
        {
            Vector3 v0 = polygon[0].Position;
            Vector3 v1 = polygon[i].Position;
            Vector3 v2 = polygon[i + 1].Position;

            float area = Vector3.Cross(v1 - v0, v2 - v0).LengthSquared();
            if (area <= 0.000001f)
                continue;

            uint first = (uint)positions.Count;
            positions.Add(v0);
            positions.Add(v1);
            positions.Add(v2);

            normals.Add(Vector3.UnitY);
            normals.Add(Vector3.UnitY);
            normals.Add(Vector3.UnitY);

            indices.Add(first);
            indices.Add(first + 1);
            indices.Add(first + 2);
            materials.Add(materialId);
            flags.Add(TerrainSurfaceFlags.HorizontalSection);
        }
    }

    private static void AddUnique(
        SliceSample sample,
        Span<SliceSample> polygon,
        ref int count)
    {
        if (count > 0 &&
            Vector3.DistanceSquared(
                polygon[count - 1].Position,
                sample.Position) <= 0.00000001f)
            return;

        if (count < polygon.Length)
            polygon[count++] = sample;
    }
}
