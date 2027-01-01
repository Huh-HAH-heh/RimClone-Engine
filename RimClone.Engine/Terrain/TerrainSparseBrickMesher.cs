using System.Numerics;

namespace RimClone.Engine.Terrain;

internal readonly record struct TerrainSparseBrickMeshData(
    Vector3[] Positions,
    uint[] Indices,
    uint[] WireframeEdges);

/// <summary>
/// Tessellates the same Q8-quantized, 4 m trilinear field sampled by
/// TerrainVolumeSparseBrick.frag. Vertices are chunk-local [0, 16] coordinates.
/// A 2 m micro-grid bounds Jolt mesh cost; alignment is measured by CastRay.
/// </summary>
internal static class TerrainSparseBrickMesher
{
    public const float MicroCellSizeMeters = 2.0f;
    private const float GradientSampleOffsetMeters = 0.5f;

    private const int ChunkSizeMeters = TerrainPhysicsWorld.ChunkSizeMeters;
    private const int CoarseStrideMeters = (int)TerrainVolumeBenchSnapshot.VoxelSizeMeters;
    private const int CoarseCellsPerChunk = ChunkSizeMeters / CoarseStrideMeters;
    private const int MicroCellsPerCoarseCell = (int)(CoarseStrideMeters / MicroCellSizeMeters);
    private const int MicroCellsPerChunk = (int)(ChunkSizeMeters / MicroCellSizeMeters);
    // Each 16 m chunk owns 8 cells but samples all 9 boundary nodes (0..8).
    // The world coordinate is always chunkMin + localNode * 2 m; adjacent
    // chunks therefore evaluate the same global field at their shared plane.
    private const int MicroSide = MicroCellsPerChunk + 1;
    private const int MicroPlane = MicroSide * MicroSide;
    private const int CoarseSide = CoarseCellsPerChunk + 2;
    private const int CoarsePlane = CoarseSide * CoarseSide;
    private const int CoarseValueCount = CoarseSide * CoarseSide * CoarseSide;
    private const float VertexKeyScale = 100_000f;

    private static readonly int[][] Tetrahedra =
    [
        [0, 5, 1, 6],
        [0, 1, 2, 6],
        [0, 2, 3, 6],
        [0, 3, 7, 6],
        [0, 7, 4, 6],
        [0, 4, 5, 6]
    ];

    public static TerrainSparseBrickMeshData Build(
        TerrainDensitySnapshot source,
        uint[] pageTable,
        int chunkX,
        int chunkY,
        int chunkZ)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(pageTable);
        if (pageTable.Length != TerrainVolumeBenchSnapshot.PageTableLength)
            throw new ArgumentException("SparseBrick page table has an invalid size.", nameof(pageTable));

        Vector3 worldOrigin = source.OriginMeters;
        Vector3 expectedOrigin = new(
            -TerrainVolumeBenchSnapshot.RegionHalfWidthMeters,
            0f,
            -TerrainVolumeBenchSnapshot.RegionHalfDepthMeters);
        if (Vector3.DistanceSquared(worldOrigin, expectedOrigin) > 1e-6f)
            throw new InvalidOperationException(
                $"SparseBrick bounds origin {expectedOrigin} does not match terrain origin {worldOrigin}.");

        // Include both boundary planes (0 and 16 m): a 9 x 9 x 9 node
        // lattice describes 8 x 8 x 8 cells. The last node is intentionally
        // shared in world space with the first node of the neighboring chunk.
        // Keep one positive 4 m source sample beyond the last plane so trilinear
        // evaluation at the outer boundary is complete.
        var coarse = new float[CoarseValueCount];
        // Coarse indices are global SparseBrick indices. ReadSparseValue samples
        // the committed TerrainDensitySnapshot (including Carve/Raise changes)
        // and re-encodes it to the same Q8 field consumed by the GPU renderer.
        int coarseStartX = chunkX * CoarseCellsPerChunk;
        int coarseStartY = chunkY * CoarseCellsPerChunk;
        int coarseStartZ = chunkZ * CoarseCellsPerChunk;

        for (int z = 0; z < CoarseSide; z++)
        for (int y = 0; y < CoarseSide; y++)
        for (int x = 0; x < CoarseSide; x++)
        {
            coarse[x + y * CoarseSide + z * CoarsePlane] = ReadSparseValue(
                source, pageTable,
                coarseStartX + x,
                coarseStartY + y,
                coarseStartZ + z);
        }

        var activeCoarseCells = new bool[
            CoarseCellsPerChunk * CoarseCellsPerChunk * CoarseCellsPerChunk];
        int activeCoarseCount = 0;
        for (int z = 0; z < CoarseCellsPerChunk; z++)
        for (int y = 0; y < CoarseCellsPerChunk; y++)
        for (int x = 0; x < CoarseCellsPerChunk; x++)
        {
            bool firstSolid = -CoarseAt(x, y, z) > 0f;
            bool crossesSurface =
                (-CoarseAt(x + 1, y, z) > 0f) != firstSolid ||
                (-CoarseAt(x, y + 1, z) > 0f) != firstSolid ||
                (-CoarseAt(x + 1, y + 1, z) > 0f) != firstSolid ||
                (-CoarseAt(x, y, z + 1) > 0f) != firstSolid ||
                (-CoarseAt(x + 1, y, z + 1) > 0f) != firstSolid ||
                (-CoarseAt(x, y + 1, z + 1) > 0f) != firstSolid ||
                (-CoarseAt(x + 1, y + 1, z + 1) > 0f) != firstSolid;
            if (!crossesSurface)
                continue;

            activeCoarseCells[x + y * CoarseCellsPerChunk +
                              z * CoarseCellsPerChunk * CoarseCellsPerChunk] = true;
            activeCoarseCount++;
        }

        if (activeCoarseCount == 0)
            return new TerrainSparseBrickMeshData([], [], []);

        // Only fill micro samples in coarse cells whose eight Q8 corners have
        // mixed signs. A trilinear cell with eight same-sign corners cannot
        // contain a zero crossing, so it cannot contribute a surface triangle.
        var microDensity = new float[MicroSide * MicroSide * MicroSide];
        for (int cz = 0; cz < CoarseCellsPerChunk; cz++)
        for (int cy = 0; cy < CoarseCellsPerChunk; cy++)
        for (int cx = 0; cx < CoarseCellsPerChunk; cx++)
        {
            int activeIndex = cx + cy * CoarseCellsPerChunk +
                              cz * CoarseCellsPerChunk * CoarseCellsPerChunk;
            if (!activeCoarseCells[activeIndex])
                continue;

            float d000 = -CoarseAt(cx, cy, cz);
            float d100 = -CoarseAt(cx + 1, cy, cz);
            float d010 = -CoarseAt(cx, cy + 1, cz);
            float d110 = -CoarseAt(cx + 1, cy + 1, cz);
            float d001 = -CoarseAt(cx, cy, cz + 1);
            float d101 = -CoarseAt(cx + 1, cy, cz + 1);
            float d011 = -CoarseAt(cx, cy + 1, cz + 1);
            float d111 = -CoarseAt(cx + 1, cy + 1, cz + 1);

            int baseX = cx * MicroCellsPerCoarseCell;
            int baseY = cy * MicroCellsPerCoarseCell;
            int baseZ = cz * MicroCellsPerCoarseCell;
            for (int z = 0; z <= MicroCellsPerCoarseCell; z++)
            for (int y = 0; y <= MicroCellsPerCoarseCell; y++)
            for (int x = 0; x <= MicroCellsPerCoarseCell; x++)
            {
                float tx = x / (float)MicroCellsPerCoarseCell;
                float ty = y / (float)MicroCellsPerCoarseCell;
                float tz = z / (float)MicroCellsPerCoarseCell;
                float z0 = Lerp(Lerp(d000, d100, tx), Lerp(d010, d110, tx), ty);
                float z1 = Lerp(Lerp(d001, d101, tx), Lerp(d011, d111, tx), ty);
                microDensity[MicroIndex(baseX + x, baseY + y, baseZ + z)] = Lerp(z0, z1, tz);
            }
        }

        var positions = new List<Vector3>(16_384);
        var indices = new List<uint>(32_768);
        var vertexLookup = new Dictionary<VertexKey, uint>(16_384);
        Span<Vector3> cubePositions = stackalloc Vector3[8];
        Span<float> cubeDensity = stackalloc float[8];
        Span<int> inside = stackalloc int[4];
        Span<int> outside = stackalloc int[4];

        for (int cz = 0; cz < CoarseCellsPerChunk; cz++)
        for (int cy = 0; cy < CoarseCellsPerChunk; cy++)
        for (int cx = 0; cx < CoarseCellsPerChunk; cx++)
        {
            int activeIndex = cx + cy * CoarseCellsPerChunk +
                              cz * CoarseCellsPerChunk * CoarseCellsPerChunk;
            if (!activeCoarseCells[activeIndex])
                continue;

            int baseX = cx * MicroCellsPerCoarseCell;
            int baseY = cy * MicroCellsPerCoarseCell;
            int baseZ = cz * MicroCellsPerCoarseCell;
            for (int lz = 0; lz < MicroCellsPerCoarseCell; lz++)
            for (int ly = 0; ly < MicroCellsPerCoarseCell; ly++)
            for (int lx = 0; lx < MicroCellsPerCoarseCell; lx++)
            {
                int x = baseX + lx;
                int y = baseY + ly;
                int z = baseZ + lz;
                cubeDensity[0] = MicroAt(x, y, z);
                cubeDensity[1] = MicroAt(x + 1, y, z);
                cubeDensity[2] = MicroAt(x + 1, y + 1, z);
                cubeDensity[3] = MicroAt(x, y + 1, z);
                cubeDensity[4] = MicroAt(x, y, z + 1);
                cubeDensity[5] = MicroAt(x + 1, y, z + 1);
                cubeDensity[6] = MicroAt(x + 1, y + 1, z + 1);
                cubeDensity[7] = MicroAt(x, y + 1, z + 1);

                bool firstSolid = cubeDensity[0] > 0f;
                bool crossesSurface = false;
                for (int corner = 1; corner < 8; corner++)
                    crossesSurface |= (cubeDensity[corner] > 0f) != firstSolid;
                if (!crossesSurface)
                    continue;

                float wx = x * MicroCellSizeMeters;
                float wy = y * MicroCellSizeMeters;
                float wz = z * MicroCellSizeMeters;
                cubePositions[0] = new Vector3(wx, wy, wz);
                cubePositions[1] = new Vector3(wx + MicroCellSizeMeters, wy, wz);
                cubePositions[2] = new Vector3(wx + MicroCellSizeMeters, wy + MicroCellSizeMeters, wz);
                cubePositions[3] = new Vector3(wx, wy + MicroCellSizeMeters, wz);
                cubePositions[4] = new Vector3(wx, wy, wz + MicroCellSizeMeters);
                cubePositions[5] = new Vector3(wx + MicroCellSizeMeters, wy, wz + MicroCellSizeMeters);
                cubePositions[6] = new Vector3(wx + MicroCellSizeMeters, wy + MicroCellSizeMeters, wz + MicroCellSizeMeters);
                cubePositions[7] = new Vector3(wx, wy + MicroCellSizeMeters, wz + MicroCellSizeMeters);

                for (int tetraIndex = 0; tetraIndex < Tetrahedra.Length; tetraIndex++)
                {
                    PolygonizeTetra(
                        cubePositions, cubeDensity, Tetrahedra[tetraIndex],
                        coarse, inside, outside, positions, indices, vertexLookup);
                }
            }
        }

        if (indices.Count == 0)
            return new TerrainSparseBrickMeshData([], [], []);

        var edgeSet = new HashSet<ulong>(indices.Count);
        var edges = new List<uint>(indices.Count);
        for (int i = 0; i < indices.Count; i += 3)
        {
            AddEdge(indices[i], indices[i + 1], edgeSet, edges);
            AddEdge(indices[i + 1], indices[i + 2], edgeSet, edges);
            AddEdge(indices[i + 2], indices[i], edgeSet, edges);
        }

        return new TerrainSparseBrickMeshData(
            positions.ToArray(),
            indices.ToArray(),
            edges.ToArray());

        float CoarseAt(int x, int y, int z) =>
            coarse[x + y * CoarseSide + z * CoarsePlane];

        float MicroAt(int x, int y, int z) =>
            microDensity[MicroIndex(x, y, z)];
    }

    public static float SampleSparseDistance(
        TerrainDensitySnapshot source,
        uint[] pageTable,
        float worldX,
        float worldY,
        float worldZ)
    {
        Vector3 origin = source.OriginMeters;
        float gx = (worldX - origin.X) / TerrainVolumeBenchSnapshot.VoxelSizeMeters;
        float gy = (worldY - origin.Y) / TerrainVolumeBenchSnapshot.VoxelSizeMeters;
        float gz = (worldZ - origin.Z) / TerrainVolumeBenchSnapshot.VoxelSizeMeters;
        int x = (int)MathF.Floor(gx);
        int y = (int)MathF.Floor(gy);
        int z = (int)MathF.Floor(gz);
        float tx = gx - x;
        float ty = gy - y;
        float tz = gz - z;

        float d000 = ReadSparseValue(source, pageTable, x, y, z);
        float d100 = ReadSparseValue(source, pageTable, x + 1, y, z);
        float d010 = ReadSparseValue(source, pageTable, x, y + 1, z);
        float d110 = ReadSparseValue(source, pageTable, x + 1, y + 1, z);
        float d001 = ReadSparseValue(source, pageTable, x, y, z + 1);
        float d101 = ReadSparseValue(source, pageTable, x + 1, y, z + 1);
        float d011 = ReadSparseValue(source, pageTable, x, y + 1, z + 1);
        float d111 = ReadSparseValue(source, pageTable, x + 1, y + 1, z + 1);

        float z0 = Lerp(Lerp(d000, d100, tx), Lerp(d010, d110, tx), ty);
        float z1 = Lerp(Lerp(d001, d101, tx), Lerp(d011, d111, tx), ty);
        return Lerp(z0, z1, tz);
    }

    public static bool TryFindSurfaceY(
        TerrainDensitySnapshot source,
        uint[] pageTable,
        float worldX,
        float worldZ,
        float referenceY,
        out float surfaceY)
    {
        surfaceY = float.NaN;
        if (!float.IsFinite(worldX) || !float.IsFinite(worldZ) || !float.IsFinite(referenceY))
            return false;

        Vector3 origin = source.OriginMeters;
        float upperY = origin.Y + (TerrainVolumeBenchSnapshot.SampleCountY - 1) *
                      TerrainVolumeBenchSnapshot.VoxelSizeMeters;
        // At fixed XZ, the 4 m trilinear field is linear inside each vertical
        // source interval. Scan at source spacing, not the collision mesh LOD.
        const float scanStep = TerrainVolumeBenchSnapshot.VoxelSizeMeters;
        float previousY = origin.Y;
        float previous = SampleSparseDistance(source, pageTable, worldX, previousY, worldZ);
        float bestDistance = float.PositiveInfinity;

        int scanCount = (int)MathF.Ceiling((upperY - origin.Y) / scanStep);
        for (int i = 1; i <= scanCount; i++)
        {
            float currentY = Math.Min(upperY, origin.Y + i * scanStep);
            float current = SampleSparseDistance(source, pageTable, worldX, currentY, worldZ);
            if ((previous < 0f) != (current < 0f))
            {
                float denominator = previous - current;
                float t = MathF.Abs(denominator) > 1e-8f
                    ? Math.Clamp(previous / denominator, 0f, 1f)
                    : 0.5f;
                float candidate = previousY + (currentY - previousY) * t;
                float distance = MathF.Abs(candidate - referenceY);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    surfaceY = candidate;
                }
            }
            else if (current == 0f)
            {
                float distance = MathF.Abs(currentY - referenceY);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    surfaceY = currentY;
                }
            }

            previous = current;
            previousY = currentY;
        }

        return float.IsFinite(surfaceY);
    }

    public static bool TryFindSurfaceYNear(
        TerrainDensitySnapshot source,
        uint[] pageTable,
        float worldX,
        float worldZ,
        float referenceY,
        float maximumDistance,
        out float surfaceY)
    {
        surfaceY = float.NaN;
        if (!float.IsFinite(worldX) || !float.IsFinite(worldZ) ||
            !float.IsFinite(referenceY) || !float.IsFinite(maximumDistance) ||
            maximumDistance < 0f)
            return false;

        Vector3 origin = source.OriginMeters;
        float worldMaxY = origin.Y +
            (TerrainVolumeBenchSnapshot.SampleCountY - 1) *
            TerrainVolumeBenchSnapshot.VoxelSizeMeters;
        float lowerY = MathF.Max(origin.Y, referenceY - maximumDistance);
        float upperY = MathF.Min(worldMaxY, referenceY + maximumDistance);
        if (lowerY > upperY)
            return false;

        int firstCell = Math.Max(0, (int)MathF.Floor(
            (lowerY - origin.Y) / TerrainVolumeBenchSnapshot.VoxelSizeMeters));
        int lastCell = Math.Min(
            TerrainVolumeBenchSnapshot.SampleCountY - 2,
            (int)MathF.Floor(
                (upperY - origin.Y) / TerrainVolumeBenchSnapshot.VoxelSizeMeters));

        float bestDistance = float.PositiveInfinity;
        for (int y = firstCell; y <= lastCell; y++)
        {
            float cellMinY = origin.Y + y * TerrainVolumeBenchSnapshot.VoxelSizeMeters;
            float cellMaxY = cellMinY + TerrainVolumeBenchSnapshot.VoxelSizeMeters;
            float sampleMinY = MathF.Max(cellMinY, lowerY);
            float sampleMaxY = MathF.Min(cellMaxY, upperY);
            float d0 = SampleSparseDistance(source, pageTable, worldX, sampleMinY, worldZ);
            float d1 = SampleSparseDistance(source, pageTable, worldX, sampleMaxY, worldZ);

            if (d0 == 0f)
            {
                float distance = MathF.Abs(sampleMinY - referenceY);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    surfaceY = sampleMinY;
                }
            }

            if ((d0 < 0f) == (d1 < 0f) || d0 == d1)
                continue;

            // At fixed XZ the renderer's trilinear field is linear along Y
            // inside a 4 m sample interval, so this is the exact zero crossing.
            float t = Math.Clamp(d0 / (d0 - d1), 0f, 1f);
            float candidate = sampleMinY + (sampleMaxY - sampleMinY) * t;
            float candidateDistance = MathF.Abs(candidate - referenceY);
            if (candidateDistance >= bestDistance)
                continue;

            bestDistance = candidateDistance;
            surfaceY = candidate;
        }

        if (float.IsFinite(surfaceY))
            return true;

        float finalDistance = SampleSparseDistance(source, pageTable, worldX, upperY, worldZ);
        if (finalDistance == 0f)
        {
            surfaceY = upperY;
            return true;
        }
        return false;
    }

    public static Vector3 SampleSparseNormal(
        TerrainDensitySnapshot source,
        uint[] pageTable,
        Vector3 worldPosition)
    {
        // Match TerrainVolumeSparseBrick.frag::sampleGradient exactly.
        const float radius = TerrainVolumeBenchSnapshot.VoxelSizeMeters * 0.75f;
        Vector3 dx = new(radius, 0f, 0f);
        Vector3 dy = new(0f, radius, 0f);
        Vector3 dz = new(0f, 0f, radius);
        Vector3 gradient = new(
            SampleSparseDistance(source, pageTable, worldPosition.X + dx.X, worldPosition.Y, worldPosition.Z) -
                SampleSparseDistance(source, pageTable, worldPosition.X - dx.X, worldPosition.Y, worldPosition.Z),
            SampleSparseDistance(source, pageTable, worldPosition.X, worldPosition.Y + dy.Y, worldPosition.Z) -
                SampleSparseDistance(source, pageTable, worldPosition.X, worldPosition.Y - dy.Y, worldPosition.Z),
            SampleSparseDistance(source, pageTable, worldPosition.X, worldPosition.Y, worldPosition.Z + dz.Z) -
                SampleSparseDistance(source, pageTable, worldPosition.X, worldPosition.Y, worldPosition.Z - dz.Z));
        float lengthSquared = gradient.LengthSquared();
        return float.IsFinite(lengthSquared) && lengthSquared > 1e-10f
            ? gradient / MathF.Sqrt(lengthSquared)
            : Vector3.UnitY;
    }

    private static float ReadSparseValue(
        TerrainDensitySnapshot source,
        uint[] pageTable,
        int x,
        int y,
        int z)
    {
        if (y < 0)
            return -TerrainVolumeBenchSnapshot.DistanceBandMeters;
        if (x < 0 || x >= TerrainVolumeBenchSnapshot.SampleCountX ||
            y >= TerrainVolumeBenchSnapshot.SampleCountY ||
            z < 0 || z >= TerrainVolumeBenchSnapshot.SampleCountZ)
            return TerrainVolumeBenchSnapshot.DistanceBandMeters;

        int sampleX = x * TerrainVolumeBenchSnapshot.SampleStride;
        int sampleY = y * TerrainVolumeBenchSnapshot.SampleStride;
        int sampleZ = z * TerrainVolumeBenchSnapshot.SampleStride;

        int pageX = x / TerrainVolumeBenchSnapshot.BrickSize;
        int pageY = y / TerrainVolumeBenchSnapshot.BrickSize;
        int pageZ = z / TerrainVolumeBenchSnapshot.BrickSize;
        int tableIndex =
            (pageZ * TerrainVolumeBenchSnapshot.PageCountY + pageY) *
            TerrainVolumeBenchSnapshot.PageCountX + pageX;
        uint allocation = pageTable[tableIndex];

        // A sentinel is valid only while its source region has no committed
        // storage override. Carve/Raise edits can create density overrides in
        // a page that was previously classified as uniform air/solid.
        if (allocation == TerrainVolumeBenchSnapshot.SolidPageIndex ||
            allocation == TerrainVolumeBenchSnapshot.AirPageIndex)
        {
            bool hasStoredOverride = source.IntersectsStoredBlocks(
                new TerrainSourceNodeKey(sampleX, sampleY, sampleZ, 0));
            if (!hasStoredOverride)
            {
                return allocation == TerrainVolumeBenchSnapshot.SolidPageIndex
                    ? -TerrainVolumeBenchSnapshot.DistanceBandMeters
                    : TerrainVolumeBenchSnapshot.DistanceBandMeters;
            }
        }

        short q8 = TerrainVolumeBenchSnapshot.EncodeSignedDistanceFromMainDensity(
            source.GetDensity(sampleX, sampleY, sampleZ));
        return TerrainVolumeBenchSnapshot.DecodeSignedDistance(q8);
    }

    private static void PolygonizeTetra(
        Span<Vector3> cubePositions,
        Span<float> cubeDensity,
        int[] tetra,
        float[] coarse,
        Span<int> inside,
        Span<int> outside,
        List<Vector3> positions,
        List<uint> indices,
        Dictionary<VertexKey, uint> vertexLookup)
    {
        int insideCount = 0;
        int outsideCount = 0;
        Vector3 insideCenter = Vector3.Zero;
        Vector3 outsideCenter = Vector3.Zero;

        for (int i = 0; i < 4; i++)
        {
            int vertex = tetra[i];
            if (cubeDensity[vertex] > 0f)
            {
                inside[insideCount++] = vertex;
                insideCenter += cubePositions[vertex];
            }
            else
            {
                outside[outsideCount++] = vertex;
                outsideCenter += cubePositions[vertex];
            }
        }

        if (insideCount == 0 || insideCount == 4)
            return;

        Vector3 outward = outsideCenter / outsideCount - insideCenter / insideCount;
        if (outward.LengthSquared() <= 1e-12f)
            return;
        outward = Vector3.Normalize(outward);

        if (insideCount == 1)
        {
            Vector3 a = Intersect(cubePositions, cubeDensity, inside[0], outside[0], coarse);
            Vector3 b = Intersect(cubePositions, cubeDensity, inside[0], outside[1], coarse);
            Vector3 c = Intersect(cubePositions, cubeDensity, inside[0], outside[2], coarse);
            AddTriangle(a, b, c, outward, coarse, positions, indices, vertexLookup);
        }
        else if (insideCount == 3)
        {
            Vector3 a = Intersect(cubePositions, cubeDensity, inside[0], outside[0], coarse);
            Vector3 b = Intersect(cubePositions, cubeDensity, inside[1], outside[0], coarse);
            Vector3 c = Intersect(cubePositions, cubeDensity, inside[2], outside[0], coarse);
            AddTriangle(a, b, c, outward, coarse, positions, indices, vertexLookup);
        }
        else
        {
            Vector3 p00 = Intersect(cubePositions, cubeDensity, inside[0], outside[0], coarse);
            Vector3 p01 = Intersect(cubePositions, cubeDensity, inside[0], outside[1], coarse);
            Vector3 p10 = Intersect(cubePositions, cubeDensity, inside[1], outside[0], coarse);
            Vector3 p11 = Intersect(cubePositions, cubeDensity, inside[1], outside[1], coarse);
            AddTriangle(p00, p01, p11, outward, coarse, positions, indices, vertexLookup);
            AddTriangle(p00, p11, p10, outward, coarse, positions, indices, vertexLookup);
        }
    }

    private static Vector3 Intersect(
        Span<Vector3> positions,
        Span<float> density,
        int insideVertex,
        int outsideVertex,
        float[] coarse)
    {
        Vector3 a = positions[insideVertex];
        Vector3 b = positions[outsideVertex];
        bool insidePositive = density[insideVertex] > 0f;
        float low = 0f;
        float high = 1f;

        // Diagonal tetrahedron edges do not follow an axis. Refine the crossing
        // against the original coarse trilinear SparseBrick field instead of
        // assuming that the field is linear along that diagonal.
        for (int iteration = 0; iteration < 8; iteration++)
        {
            float middle = (low + high) * 0.5f;
            Vector3 point = Vector3.Lerp(a, b, middle);
            float sample = SampleCoarseDensity(coarse, point);
            if ((sample > 0f) == insidePositive)
                low = middle;
            else
                high = middle;
        }

        return Vector3.Lerp(a, b, (low + high) * 0.5f);
    }

    private static float SampleCoarseDensity(float[] coarse, Vector3 localPosition)
    {
        float gx = localPosition.X / CoarseStrideMeters;
        float gy = localPosition.Y / CoarseStrideMeters;
        float gz = localPosition.Z / CoarseStrideMeters;
        int x = Math.Clamp((int)MathF.Floor(gx), 0, CoarseCellsPerChunk);
        int y = Math.Clamp((int)MathF.Floor(gy), 0, CoarseCellsPerChunk);
        int z = Math.Clamp((int)MathF.Floor(gz), 0, CoarseCellsPerChunk);
        float tx = gx - x;
        float ty = gy - y;
        float tz = gz - z;

        float z0 = Lerp(
            Lerp(coarse[x + y * CoarseSide + z * CoarsePlane],
                 coarse[x + 1 + y * CoarseSide + z * CoarsePlane], tx),
            Lerp(coarse[x + (y + 1) * CoarseSide + z * CoarsePlane],
                 coarse[x + 1 + (y + 1) * CoarseSide + z * CoarsePlane], tx),
            ty);
        float z1 = Lerp(
            Lerp(coarse[x + y * CoarseSide + (z + 1) * CoarsePlane],
                 coarse[x + 1 + y * CoarseSide + (z + 1) * CoarsePlane], tx),
            Lerp(coarse[x + (y + 1) * CoarseSide + (z + 1) * CoarsePlane],
                 coarse[x + 1 + (y + 1) * CoarseSide + (z + 1) * CoarsePlane], tx),
            ty);
        return -Lerp(z0, z1, tz);
    }

    private static Vector3 SampleCoarseGradient(float[] coarse, Vector3 position)
    {
        float offset = GradientSampleOffsetMeters;
        Vector3 dx = new(offset, 0f, 0f);
        Vector3 dy = new(0f, offset, 0f);
        Vector3 dz = new(0f, 0f, offset);
        return new Vector3(
            SampleCoarseDensity(coarse, position + dx) - SampleCoarseDensity(coarse, position - dx),
            SampleCoarseDensity(coarse, position + dy) - SampleCoarseDensity(coarse, position - dy),
            SampleCoarseDensity(coarse, position + dz) - SampleCoarseDensity(coarse, position - dz));
    }

    private static void AddTriangle(
        Vector3 a,
        Vector3 b,
        Vector3 c,
        Vector3 targetNormal,
        float[] coarse,
        List<Vector3> positions,
        List<uint> indices,
        Dictionary<VertexKey, uint> vertexLookup)
    {
        Vector3 cross = Vector3.Cross(b - a, c - a);
        if (!float.IsFinite(cross.X) || !float.IsFinite(cross.Y) ||
            !float.IsFinite(cross.Z) || cross.LengthSquared() <= 1e-12f)
            return;
        Vector3 centroid = (a + b + c) / 3f;
        Vector3 gradient = SampleCoarseGradient(coarse, centroid);
        float gradientLengthSquared = gradient.LengthSquared();
        // The sampled density is positive inside solid, so -gradient points into air.
        Vector3 outward = float.IsFinite(gradientLengthSquared) &&
                          gradientLengthSquared > 1e-10f
            ? -gradient
            : targetNormal;
        if (Vector3.Dot(cross, outward) < 0f)
            (b, c) = (c, b);

        uint ia = AddVertex(a, positions, vertexLookup);
        uint ib = AddVertex(b, positions, vertexLookup);
        uint ic = AddVertex(c, positions, vertexLookup);
        if (ia == ib || ib == ic || ic == ia)
            return;

        indices.Add(ia);
        indices.Add(ib);
        indices.Add(ic);
    }

    private static uint AddVertex(
        Vector3 position,
        List<Vector3> positions,
        Dictionary<VertexKey, uint> vertexLookup)
    {
        var key = new VertexKey(
            (int)MathF.Round(position.X * VertexKeyScale),
            (int)MathF.Round(position.Y * VertexKeyScale),
            (int)MathF.Round(position.Z * VertexKeyScale));
        if (vertexLookup.TryGetValue(key, out uint existing))
            return existing;

        uint index = checked((uint)positions.Count);
        vertexLookup.Add(key, index);
        positions.Add(position);
        return index;
    }

    private static void AddEdge(uint a, uint b, HashSet<ulong> edgesSet, List<uint> edges)
    {
        uint min = Math.Min(a, b);
        uint max = Math.Max(a, b);
        ulong key = ((ulong)min << 32) | max;
        if (!edgesSet.Add(key))
            return;
        edges.Add(a);
        edges.Add(b);
    }

    private static int MicroIndex(int x, int y, int z) => x + y * MicroSide + z * MicroPlane;

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private readonly record struct VertexKey(int X, int Y, int Z);
}
