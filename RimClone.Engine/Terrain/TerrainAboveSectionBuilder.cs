using System.Numerics;

namespace RimClone.Engine.Terrain;

/// <summary>
/// Extracts the visible SDF boundary above a horizontal section plane.
/// The 12 m world overview keeps the full upper volume affordable while
/// preserving large cliffs, mountain forms and broad cave passages.
/// </summary>
internal static class TerrainAboveSectionBuilder
{
    public const int WorldStepMeters = 12;
    private const float DensityEpsilon = 0.000001f;

    public static TerrainSurfacePacket Build(
        TerrainWorldData world,
        float requestedHeightMeters,
        int stepMeters = WorldStepMeters)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (stepMeters <= 0)
            throw new ArgumentOutOfRangeException(nameof(stepMeters));

        int stride = (int)MathF.Round(stepMeters / TerrainGrid.SampleSpacingMeters);
        if (stride <= 0 ||
            MathF.Abs(stride * TerrainGrid.SampleSpacingMeters - stepMeters) > DensityEpsilon)
            throw new ArgumentOutOfRangeException(nameof(stepMeters));

        long sourceVersion = world.Version;
        int startY = Math.Clamp(
            (int)MathF.Round(
                Math.Clamp(requestedHeightMeters, 0f, TerrainWorldData.WorldHeightMeters) /
                TerrainGrid.SampleSpacingMeters),
            0,
            world.HeightSamples - 1);

        // One negative-density sample outside X/Z closes the world boundary.
        int[] xs = BuildAxis(-stride, world.WidthCells + stride, stride);
        int[] ys = BuildVerticalAxis(startY, world.HeightCells, stride);
        int[] zs = BuildAxis(-stride, world.DepthCells + stride, stride);

        int sampleXCount = xs.Length;
        int sampleYCount = ys.Length;
        int sampleZCount = zs.Length;
        int cellsX = sampleXCount - 1;
        int cellsY = sampleYCount - 1;
        int cellsZ = sampleZCount - 1;

        TerrainChunkCoord chunk = new(-3, -3, -3);
        if (cellsX <= 0 || cellsY <= 0 || cellsZ <= 0)
            return EmptyPacket(chunk, sourceVersion);

        int samplePlane = checked(sampleXCount * sampleYCount);
        float[] density = new float[checked(samplePlane * sampleZCount)];

        // The source is read-only for the duration of the build. Each worker
        // owns a complete Z/Y row, so there are no shared writes or locks.
        Parallel.For(0, sampleYCount * sampleZCount, row =>
        {
            int z = row / sampleYCount;
            int y = row - z * sampleYCount;
            int rowOffset = z * samplePlane + y * sampleXCount;
            int worldY = ys[y];
            int worldZ = zs[z];

            for (int x = 0; x < sampleXCount; x++)
                density[rowOffset + x] = world.GetDensity(xs[x], worldY, worldZ);
        });

        int cellPlane = checked(cellsX * cellsY);
        int[] vertexMap = new int[checked(cellPlane * cellsZ)];
        Array.Fill(vertexMap, -1);

        var positions = new List<Vector3>(131_072);
        var normals = new List<Vector3>(131_072);
        var indices = new List<uint>(262_144);
        var materials = new List<ushort>(131_072);
        var flags = new List<ushort>(131_072);

        // Surface Nets: one averaged edge-crossing vertex per occupied cell.
        for (int z = 0; z < cellsZ; z++)
        for (int y = 0; y < cellsY; y++)
        for (int x = 0; x < cellsX; x++)
        {
            float d0 = DensityAt(x, y, z);
            float d1 = DensityAt(x + 1, y, z);
            float d2 = DensityAt(x + 1, y + 1, z);
            float d3 = DensityAt(x, y + 1, z);
            float d4 = DensityAt(x, y, z + 1);
            float d5 = DensityAt(x + 1, y, z + 1);
            float d6 = DensityAt(x + 1, y + 1, z + 1);
            float d7 = DensityAt(x, y + 1, z + 1);

            bool solid = d0 > 0f;
            if ((d1 > 0f) == solid &&
                (d2 > 0f) == solid &&
                (d3 > 0f) == solid &&
                (d4 > 0f) == solid &&
                (d5 > 0f) == solid &&
                (d6 > 0f) == solid &&
                (d7 > 0f) == solid)
                continue;

            Vector3 p0 = GridPosition(x, y, z);
            Vector3 p1 = GridPosition(x + 1, y, z);
            Vector3 p2 = GridPosition(x + 1, y + 1, z);
            Vector3 p3 = GridPosition(x, y + 1, z);
            Vector3 p4 = GridPosition(x, y, z + 1);
            Vector3 p5 = GridPosition(x + 1, y, z + 1);
            Vector3 p6 = GridPosition(x + 1, y + 1, z + 1);
            Vector3 p7 = GridPosition(x, y + 1, z + 1);

            Vector3 sum = Vector3.Zero;
            int crossings = 0;

            AddCrossing(d0, d1, p0, p1, ref sum, ref crossings);
            AddCrossing(d1, d2, p1, p2, ref sum, ref crossings);
            AddCrossing(d2, d3, p2, p3, ref sum, ref crossings);
            AddCrossing(d3, d0, p3, p0, ref sum, ref crossings);
            AddCrossing(d4, d5, p4, p5, ref sum, ref crossings);
            AddCrossing(d5, d6, p5, p6, ref sum, ref crossings);
            AddCrossing(d6, d7, p6, p7, ref sum, ref crossings);
            AddCrossing(d7, d4, p7, p4, ref sum, ref crossings);
            AddCrossing(d0, d4, p0, p4, ref sum, ref crossings);
            AddCrossing(d1, d5, p1, p5, ref sum, ref crossings);
            AddCrossing(d2, d6, p2, p6, ref sum, ref crossings);
            AddCrossing(d3, d7, p3, p7, ref sum, ref crossings);

            if (crossings == 0)
                continue;

            float inverseDx = 1f /
                ((xs[x + 1] - xs[x]) * TerrainGrid.SampleSpacingMeters);
            float inverseDy = 1f /
                ((ys[y + 1] - ys[y]) * TerrainGrid.SampleSpacingMeters);
            float inverseDz = 1f /
                ((zs[z + 1] - zs[z]) * TerrainGrid.SampleSpacingMeters);

            Vector3 gradient = new(
                (d1 + d2 + d5 + d6 - d0 - d3 - d4 - d7) * 0.25f * inverseDx,
                (d2 + d3 + d6 + d7 - d0 - d1 - d4 - d5) * 0.25f * inverseDy,
                (d4 + d5 + d6 + d7 - d0 - d1 - d2 - d3) * 0.25f * inverseDz);

            Vector3 normal = gradient.LengthSquared() > 1e-12f
                ? Vector3.Normalize(-gradient)
                : Vector3.UnitY;

            vertexMap[CellIndex(x, y, z)] = positions.Count;
            positions.Add(sum / crossings);
            normals.Add(normal);
        }

        // X edges. The lowest Y row is omitted so the horizontal cut cap
        // remains owned exclusively by TerrainHorizontalSliceBuilder.
        for (int z = 1; z < cellsZ; z++)
        for (int y = 1; y < cellsY; y++)
        for (int x = 0; x < cellsX; x++)
        {
            float a = DensityAt(x, y, z);
            float b = DensityAt(x + 1, y, z);
            if ((a > 0f) == (b > 0f))
                continue;

            GetSurfaceMaterial(x, y, z, 0, a > 0f, out ushort material, out ushort triangleFlags);
            AddOwnedQuad(
                CellVertex(x, y - 1, z - 1),
                CellVertex(x, y, z - 1),
                CellVertex(x, y, z),
                CellVertex(x, y - 1, z),
                material, triangleFlags, a > 0f);
        }

        // Y edges include the first interval above the cut. These are the
        // vertical walls that meet the perimeter of the horizontal cap.
        for (int z = 1; z < cellsZ; z++)
        for (int y = 0; y < cellsY; y++)
        for (int x = 1; x < cellsX; x++)
        {
            float a = DensityAt(x, y, z);
            float b = DensityAt(x, y + 1, z);
            if ((a > 0f) == (b > 0f))
                continue;

            GetSurfaceMaterial(x, y, z, 1, a > 0f, out ushort material, out ushort triangleFlags);
            AddOwnedQuad(
                CellVertex(x - 1, y, z - 1),
                CellVertex(x - 1, y, z),
                CellVertex(x, y, z),
                CellVertex(x, y, z - 1),
                material, triangleFlags, a > 0f);
        }

        // Z edges.
        for (int z = 0; z < cellsZ; z++)
        for (int y = 1; y < cellsY; y++)
        for (int x = 1; x < cellsX; x++)
        {
            float a = DensityAt(x, y, z);
            float b = DensityAt(x, y, z + 1);
            if ((a > 0f) == (b > 0f))
                continue;

            GetSurfaceMaterial(x, y, z, 2, a > 0f, out ushort material, out ushort triangleFlags);
            AddOwnedQuad(
                CellVertex(x - 1, y - 1, z),
                CellVertex(x, y - 1, z),
                CellVertex(x, y, z),
                CellVertex(x - 1, y, z),
                material, triangleFlags, a > 0f);
        }

        return new TerrainSurfacePacket(
            chunk,
            positions.ToArray(),
            normals.ToArray(),
            indices.ToArray(),
            materials.ToArray(),
            flags.ToArray(),
            sourceVersion);

        float DensityAt(int x, int y, int z) =>
            density[x + y * sampleXCount + z * samplePlane];

        int CellIndex(int x, int y, int z) =>
            x + y * cellsX + z * cellPlane;

        int CellVertex(int x, int y, int z) =>
            vertexMap[CellIndex(x, y, z)];

        Vector3 GridPosition(int x, int y, int z) =>
            world.OriginMeters + new Vector3(xs[x], ys[y], zs[z]) *
            TerrainGrid.SampleSpacingMeters;

        void GetSurfaceMaterial(
            int x, int y, int z, int axis, bool startSolid,
            out ushort material, out ushort triangleFlags)
        {
            int sampleX = xs[x];
            int sampleY = ys[y];
            int sampleZ = zs[z];

            if (!startSolid)
            {
                if (axis == 0) sampleX = xs[x + 1];
                else if (axis == 1) sampleY = ys[y + 1];
                else sampleZ = zs[z + 1];
            }

            material = world.GetMaterialId(sampleX, sampleY, sampleZ);
            if (material == 0)
                material = 1;

            triangleFlags = (ushort)(
                world.GetFlags(sampleX, sampleY, sampleZ) |
                TerrainSurfaceFlags.AboveSection);
        }

        void AddOwnedQuad(
            int i0, int i1, int i2, int i3,
            ushort material, ushort triangleFlags, bool startSolid)
        {
            if (i0 < 0 || i1 < 0 || i2 < 0 || i3 < 0)
                return;

            if (startSolid)
            {
                AddTriangle(i0, i1, i2, material, triangleFlags);
                AddTriangle(i0, i2, i3, material, triangleFlags);
            }
            else
            {
                AddTriangle(i0, i3, i2, material, triangleFlags);
                AddTriangle(i0, i2, i1, material, triangleFlags);
            }
        }

        void AddTriangle(int a, int b, int c, ushort material, ushort triangleFlags)
        {
            indices.Add((uint)a);
            indices.Add((uint)b);
            indices.Add((uint)c);
            materials.Add(material);
            flags.Add(triangleFlags);
        }
    }

    private static int[] BuildAxis(int start, int end, int stride)
    {
        int count = (end - start + stride - 1) / stride + 1;
        var samples = new int[count];

        for (int i = 0; i < count; i++)
            samples[i] = Math.Min(start + i * stride, end);

        return samples;
    }

    private static int[] BuildVerticalAxis(int start, int end, int stride)
    {
        var samples = new List<int>(Math.Max(1, (end - start + stride - 1) / stride + 2))
        {
            start
        };

        // Keep a 20 cm first layer immediately above the section plane. This
        // lets the upper shell meet the cap without a full 12 m vertical gap.
        if (start < end)
            samples.Add(start + 1);

        for (int next = start + stride; next < end; next += stride)
            if (next > samples[^1])
                samples.Add(next);

        if (samples[^1] < end)
            samples.Add(end);

        return samples.ToArray();
    }

    private static void AddCrossing(
        float densityA,
        float densityB,
        Vector3 positionA,
        Vector3 positionB,
        ref Vector3 sum,
        ref int crossings)
    {
        if ((densityA > 0f) == (densityB > 0f))
            return;

        float denominator = densityA - densityB;
        if (MathF.Abs(denominator) <= DensityEpsilon)
            return;

        float t = densityA / denominator;
        sum += Vector3.Lerp(positionA, positionB, t);
        crossings++;
    }

    private static TerrainSurfacePacket EmptyPacket(TerrainChunkCoord chunk, long version) =>
        new(chunk, [], [], [], [], [], version);
}
