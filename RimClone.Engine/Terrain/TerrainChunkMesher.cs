using System.Buffers;
using System.Numerics;

namespace RimClone.Engine.Terrain;

/// <summary>
/// Surface Nets extraction over one cubic render tile. One read-only two-sample
/// halo supplies neighbouring cell vertices and central-difference context;
/// each grid edge is emitted by exactly one tile.
/// </summary>
internal static class TerrainChunkMesher
{
    private const int Cells = TerrainGrid.RenderTileCells;
    private const int SampleHalo = TerrainGrid.MesherHalo;
    private const int SampleSide = Cells + SampleHalo * 2;
    private const int CellSide = Cells + 1;
    private const int SamplePlane = SampleSide * SampleSide;
    private const int CellPlane = CellSide * CellSide;

    public static TerrainSurfacePacket? Build(
        ITerrainDensityView source,
        TerrainChunkCoord chunk)
    {
        ArgumentNullException.ThrowIfNull(source);

        int originX = chunk.X * Cells;
        int originY = chunk.Y * Cells;
        int originZ = chunk.Z * Cells;

        float[] density = ArrayPool<float>.Shared.Rent(SampleSide * SampleSide * SampleSide);
        int[] vertexMap = ArrayPool<int>.Shared.Rent(CellSide * CellSide * CellSide);

        try
        {
            for (int z = -SampleHalo; z <= Cells + SampleHalo - 1; z++)
            for (int y = -SampleHalo; y <= Cells + SampleHalo - 1; y++)
            for (int x = -SampleHalo; x <= Cells + SampleHalo - 1; x++)
            {
                int globalX = originX + x;
                int globalY = originY + y;
                int globalZ = originZ + z;
                int index = SampleIndex(x, y, z);

                density[index] = source.GetDensity(globalX, globalY, globalZ);
            }

            Array.Fill(vertexMap, -1, 0, CellSide * CellSide * CellSide);

            int cellCount = Cells * Cells * Cells;
            List<Vector3> positions = new(cellCount);
            List<Vector3> normals = new(cellCount);
            List<uint> indices = new(cellCount * 18);
            List<ushort> triangleMaterials = new(cellCount * 6);
            List<ushort> triangleFlags = new(cellCount * 6);

            Vector3 worldOrigin = source.OriginMeters;
            float spacing = TerrainGrid.SampleSpacingMeters;

            // One vertex is generated for every cell crossed by the zero isosurface.
            for (int z = -1; z < Cells; z++)
            for (int y = -1; y < Cells; y++)
            for (int x = -1; x < Cells; x++)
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

                Vector3 normalGradient = new(
                    (d1 + d2 + d5 + d6 - d0 - d3 - d4 - d7) * 0.25f,
                    (d2 + d3 + d6 + d7 - d0 - d1 - d4 - d5) * 0.25f,
                    (d4 + d5 + d6 + d7 - d0 - d1 - d2 - d3) * 0.25f);

                Vector3 normal = normalGradient.LengthSquared() > 1e-12f
                    ? Vector3.Normalize(-normalGradient)
                    : Vector3.UnitY;

                int vertexIndex = positions.Count;
                positions.Add(sum / crossings);
                normals.Add(normal);
                vertexMap[CellMapIndex(x, y, z)] = vertexIndex;
            }

            // Each tile owns the grid edges whose start sample is in [0, Cells).
            // The end sample at Cells is intentionally sampled as well, so adjacent
            // tiles share the complete 0..16 boundary data without duplicate quads.
            // Winding is reversed when the solid side changes; density may have
            // either gradient sign, but the emitted surface always faces air.
            // X edges. The emitted quad winding points toward +X when the start
            // sample is solid and toward -X when the end sample is solid.
            for (int z = 0; z < Cells; z++)
            for (int y = 0; y < Cells; y++)
            for (int x = 0; x < Cells; x++)
            {
                float a = DensityAt(x, y, z);
                float b = DensityAt(x + 1, y, z);
                if ((a > 0f) == (b > 0f))
                    continue;

                ushort material = MaterialAtEdge(x, y, z, 0, a > 0f, out ushort flags);
                AddOwnedQuad(
                    CellVertex(x, y - 1, z - 1),
                    CellVertex(x, y, z - 1),
                    CellVertex(x, y, z),
                    CellVertex(x, y - 1, z),
                    material, flags, a > 0f);
            }

            // Y edges.
            for (int z = 0; z < Cells; z++)
            for (int y = 0; y < Cells; y++)
            for (int x = 0; x < Cells; x++)
            {
                float a = DensityAt(x, y, z);
                float b = DensityAt(x, y + 1, z);
                if ((a > 0f) == (b > 0f))
                    continue;

                ushort material = MaterialAtEdge(x, y, z, 1, a > 0f, out ushort flags);
                AddOwnedQuad(
                    CellVertex(x - 1, y, z - 1),
                    CellVertex(x - 1, y, z),
                    CellVertex(x, y, z),
                    CellVertex(x, y, z - 1),
                    material, flags, a > 0f);
            }

            // Z edges.
            for (int z = 0; z < Cells; z++)
            for (int y = 0; y < Cells; y++)
            for (int x = 0; x < Cells; x++)
            {
                float a = DensityAt(x, y, z);
                float b = DensityAt(x, y, z + 1);
                if ((a > 0f) == (b > 0f))
                    continue;

                ushort material = MaterialAtEdge(x, y, z, 2, a > 0f, out ushort flags);
                AddOwnedQuad(
                    CellVertex(x - 1, y - 1, z),
                    CellVertex(x, y - 1, z),
                    CellVertex(x, y, z),
                    CellVertex(x - 1, y, z),
                    material, flags, a > 0f);
            }

            if (indices.Count == 0)
                return null;

            return new TerrainSurfacePacket(
                chunk,
                positions.ToArray(),
                normals.ToArray(),
                indices.ToArray(),
                triangleMaterials.ToArray(),
                triangleFlags.ToArray(),
                source.Version);

            int SampleIndex(int x, int y, int z) =>
                (x + SampleHalo) +
                (y + SampleHalo) * SampleSide +
                (z + SampleHalo) * SamplePlane;

            int CellMapIndex(int x, int y, int z) =>
                (x + 1) + (y + 1) * CellSide + (z + 1) * CellPlane;

            float DensityAt(int x, int y, int z) =>
                density[SampleIndex(x, y, z)];

            int CellVertex(int x, int y, int z) =>
                vertexMap[CellMapIndex(x, y, z)];

            Vector3 GridPosition(float x, float y, float z) =>
                worldOrigin + new Vector3(
                    originX + x,
                    originY + y,
                    originZ + z) * spacing;

            ushort MaterialAtEdge(int x, int y, int z, int axis, bool startSolid, out ushort flags)
            {
                int sampleX = originX + x;
                int sampleY = originY + y;
                int sampleZ = originZ + z;

                if (!startSolid)
                {
                    if (axis == 0) sampleX++;
                    else if (axis == 1) sampleY++;
                    else sampleZ++;
                }

                flags = source.GetFlags(sampleX, sampleY, sampleZ);
                ushort material = source.GetMaterialId(sampleX, sampleY, sampleZ, knownSolid: true);
                return material == 0 ? (ushort)1 : material;
            }

            void AddOwnedQuad(
                int i0,
                int i1,
                int i2,
                int i3,
                ushort material,
                ushort flags,
                bool startSolid)
            {
                if (i0 < 0 || i1 < 0 || i2 < 0 || i3 < 0)
                    return;

                if (startSolid)
                {
                    AddTriangle(i0, i1, i2, material, flags);
                    AddTriangle(i0, i2, i3, material, flags);
                }
                else
                {
                    AddTriangle(i0, i3, i2, material, flags);
                    AddTriangle(i0, i2, i1, material, flags);
                }
            }

            void AddTriangle(int a, int b, int c, ushort material, ushort flags)
            {
                indices.Add((uint)a);
                indices.Add((uint)b);
                indices.Add((uint)c);
                triangleMaterials.Add(material);
                triangleFlags.Add(flags);
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(density);
            ArrayPool<int>.Shared.Return(vertexMap);
        }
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

        float t = densityA / (densityA - densityB);
        sum += Vector3.Lerp(positionA, positionB, t);
        crossings++;
    }
}
