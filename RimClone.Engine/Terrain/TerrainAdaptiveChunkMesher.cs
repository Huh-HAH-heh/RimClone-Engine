using System.Numerics;

namespace RimClone.Engine.Terrain;

/// <summary>
/// Dual-contouring style extraction over globally aligned adaptive source leaves.
/// Each packet owns one bounded 3D render tile; shared boundaries use the same
/// hierarchy decisions and a single edge owner.
/// </summary>
internal static class TerrainAdaptiveChunkMesher
{
    private readonly record struct EdgeKey(int X, int Y, int Z, byte Axis);

    public static TerrainSampleBounds GetCoreBounds(
        ITerrainDensityView source,
        TerrainChunkCoord tile)
    {
        int originX = tile.X * TerrainGrid.RenderTileCells;
        int originY = tile.Y * TerrainGrid.RenderTileCells;
        int originZ = tile.Z * TerrainGrid.RenderTileCells;

        return new TerrainSampleBounds(
            originX,
            originY,
            originZ,
            Math.Min(originX + TerrainGrid.RenderTileCells, source.WidthSamples - 1),
            Math.Min(originY + TerrainGrid.RenderTileCells, source.HeightSamples - 1),
            Math.Min(originZ + TerrainGrid.RenderTileCells, source.DepthSamples - 1));
    }

    public static TerrainSurfacePacket? Build(
        TerrainTileSnapshot source,
        TerrainHierarchyBuildResult hierarchy,
        TerrainChunkCoord chunk)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(hierarchy);
        if (hierarchy.IsStale || hierarchy.SourceVersion != source.Version)
            return null;
        if (hierarchy.Statistics.BudgetLimitedLeaves > 0)
            return TerrainChunkMesher.Build(source, chunk);

        return BuildRegion(
            source, hierarchy, GetCoreBounds(source, chunk), chunk, out _);
    }

    internal static TerrainSurfacePacket? BuildRegion(
        TerrainTileSnapshot source,
        TerrainHierarchyBuildResult hierarchy,
        in TerrainSampleBounds coreBounds,
        TerrainChunkCoord rendererKey,
        out bool incompleteTopology)
    {
        incompleteTopology = false;
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(hierarchy);
        if (coreBounds.IsEmpty ||
            hierarchy.IsStale ||
            hierarchy.SourceVersion != source.Version ||
            hierarchy.Statistics.BudgetLimitedLeaves > 0)
            return null;

        TerrainChunkCoord chunk = rendererKey;
        int minimumCellSamples = 1 << hierarchy.MinimumLevel;
        TerrainSampleBounds core = coreBounds;
        Vector3 worldOrigin = source.OriginMeters;
        float sampleSpacing = TerrainGrid.SampleSpacingMeters;

        var positions = new List<Vector3>(Math.Max(128, hierarchy.Leaves.Length / 2));
        var normals = new List<Vector3>(positions.Capacity);
        var vertexByLeaf = new Dictionary<TerrainSourceNodeKey, int>(
            Math.Min(hierarchy.Leaves.Length, 16_384));
        Span<Vector3> crossingPositions = stackalloc Vector3[12];
        Span<Vector3> crossingNormals = stackalloc Vector3[12];

        // One dual vertex for each adaptive leaf intersected by the zero set.
        foreach (TerrainNodeSummary leaf in hierarchy.Leaves)
        {
            if (!leaf.HasSurfaceData)
                continue;

            TerrainDensityCorners corners = hierarchy.GetDensityCorners(leaf);
            float d0 = corners.Get(0);
            float d1 = corners.Get(1);
            float d2 = corners.Get(2);
            float d3 = corners.Get(3);
            float d4 = corners.Get(4);
            float d5 = corners.Get(5);
            float d6 = corners.Get(6);
            float d7 = corners.Get(7);

            bool solid = d0 > 0f;
            if ((d1 > 0f) == solid &&
                (d2 > 0f) == solid &&
                (d3 > 0f) == solid &&
                (d4 > 0f) == solid &&
                (d5 > 0f) == solid &&
                (d6 > 0f) == solid &&
                (d7 > 0f) == solid)
                continue;

            int size = leaf.Key.IntervalSize;
            Vector3 p0 = GridPosition(leaf.Key.X, leaf.Key.Y, leaf.Key.Z);
            Vector3 p1 = GridPosition(leaf.Key.X + size, leaf.Key.Y, leaf.Key.Z);
            Vector3 p2 = GridPosition(leaf.Key.X + size, leaf.Key.Y + size, leaf.Key.Z);
            Vector3 p3 = GridPosition(leaf.Key.X, leaf.Key.Y + size, leaf.Key.Z);
            Vector3 p4 = GridPosition(leaf.Key.X, leaf.Key.Y, leaf.Key.Z + size);
            Vector3 p5 = GridPosition(leaf.Key.X + size, leaf.Key.Y, leaf.Key.Z + size);
            Vector3 p6 = GridPosition(leaf.Key.X + size, leaf.Key.Y + size, leaf.Key.Z + size);
            Vector3 p7 = GridPosition(leaf.Key.X, leaf.Key.Y + size, leaf.Key.Z + size);

            int crossings = 0;
            float cellMeters = size * sampleSpacing;

            AddHermiteCrossing(corners, d0, d1, p0, p1,
                new Vector3(0f, 0f, 0f), new Vector3(1f, 0f, 0f),
                cellMeters, crossingPositions, crossingNormals, ref crossings);
            AddHermiteCrossing(corners, d1, d2, p1, p2,
                new Vector3(1f, 0f, 0f), new Vector3(1f, 1f, 0f),
                cellMeters, crossingPositions, crossingNormals, ref crossings);
            AddHermiteCrossing(corners, d2, d3, p2, p3,
                new Vector3(1f, 1f, 0f), new Vector3(0f, 1f, 0f),
                cellMeters, crossingPositions, crossingNormals, ref crossings);
            AddHermiteCrossing(corners, d3, d0, p3, p0,
                new Vector3(0f, 1f, 0f), new Vector3(0f, 0f, 0f),
                cellMeters, crossingPositions, crossingNormals, ref crossings);
            AddHermiteCrossing(corners, d4, d5, p4, p5,
                new Vector3(0f, 0f, 1f), new Vector3(1f, 0f, 1f),
                cellMeters, crossingPositions, crossingNormals, ref crossings);
            AddHermiteCrossing(corners, d5, d6, p5, p6,
                new Vector3(1f, 0f, 1f), new Vector3(1f, 1f, 1f),
                cellMeters, crossingPositions, crossingNormals, ref crossings);
            AddHermiteCrossing(corners, d6, d7, p6, p7,
                new Vector3(1f, 1f, 1f), new Vector3(0f, 1f, 1f),
                cellMeters, crossingPositions, crossingNormals, ref crossings);
            AddHermiteCrossing(corners, d7, d4, p7, p4,
                new Vector3(0f, 1f, 1f), new Vector3(0f, 0f, 1f),
                cellMeters, crossingPositions, crossingNormals, ref crossings);
            AddHermiteCrossing(corners, d0, d4, p0, p4,
                new Vector3(0f, 0f, 0f), new Vector3(0f, 0f, 1f),
                cellMeters, crossingPositions, crossingNormals, ref crossings);
            AddHermiteCrossing(corners, d1, d5, p1, p5,
                new Vector3(1f, 0f, 0f), new Vector3(1f, 0f, 1f),
                cellMeters, crossingPositions, crossingNormals, ref crossings);
            AddHermiteCrossing(corners, d2, d6, p2, p6,
                new Vector3(1f, 1f, 0f), new Vector3(1f, 1f, 1f),
                cellMeters, crossingPositions, crossingNormals, ref crossings);
            AddHermiteCrossing(corners, d3, d7, p3, p7,
                new Vector3(0f, 1f, 0f), new Vector3(0f, 1f, 1f),
                cellMeters, crossingPositions, crossingNormals, ref crossings);

            if (crossings == 0)
                continue;

            Vector3 minimum = Vector3.Min(
                p0, Vector3.Min(p1, Vector3.Min(p2,
                Vector3.Min(p3, Vector3.Min(p4, Vector3.Min(p5,
                Vector3.Min(p6, p7)))))));
            Vector3 maximum = Vector3.Max(
                p0, Vector3.Max(p1, Vector3.Max(p2,
                Vector3.Max(p3, Vector3.Max(p4, Vector3.Max(p5,
                Vector3.Max(p6, p7)))))));
            Vector3 vertex = TerrainQefSolver.Solve(
                crossingPositions[..crossings],
                crossingNormals[..crossings],
                minimum,
                maximum,
                out Vector3 averageNormal);

            Vector3 local = (vertex - p0) / cellMeters;
            Vector3 gradient = corners.Gradient(local.X, local.Y, local.Z, cellMeters);
            Vector3 normal = gradient.LengthSquared() > 1e-12f
                ? Vector3.Normalize(-gradient)
                : averageNormal;

            int vertexIndex = positions.Count;
            positions.Add(vertex);
            normals.Add(normal);
            vertexByLeaf.Add(leaf.Key, vertexIndex);
        }

        if (positions.Count == 0)
            return null;

        var emittedEdges = new HashSet<EdgeKey>();
        var indices = new List<uint>(positions.Count * 6);
        var materials = new List<ushort>(positions.Count * 2);
        var flags = new List<ushort>(positions.Count * 2);
        bool missingIncidentRing = false;
        Span<int> adjacentRing = stackalloc int[4];

        // A leaf edge may be coarser than its neighbour. Split its primal edge
        // into the global minimum interval so both sides produce the same seam.
        foreach (TerrainNodeSummary leaf in hierarchy.Leaves)
        {
            if (!vertexByLeaf.ContainsKey(leaf.Key))
                continue;

            int size = leaf.Key.IntervalSize;
            for (int ySide = 0; ySide <= size; ySide += size)
            for (int zSide = 0; zSide <= size; zSide += size)
                EmitEdgeSegments(
                    0,
                    leaf.Key.X,
                    leaf.Key.Y + ySide,
                    leaf.Key.Z + zSide,
                    size, adjacentRing);

            for (int xSide = 0; xSide <= size; xSide += size)
            for (int zSide = 0; zSide <= size; zSide += size)
                EmitEdgeSegments(
                    1,
                    leaf.Key.X + xSide,
                    leaf.Key.Y,
                    leaf.Key.Z + zSide,
                    size, adjacentRing);

            for (int xSide = 0; xSide <= size; xSide += size)
            for (int ySide = 0; ySide <= size; ySide += size)
                EmitEdgeSegments(
                    2,
                    leaf.Key.X + xSide,
                    leaf.Key.Y + ySide,
                    leaf.Key.Z,
                    size, adjacentRing);
        }

        incompleteTopology = missingIncidentRing;
        if (incompleteTopology || indices.Count == 0)
            return null;

        return new TerrainSurfacePacket(
            chunk,
            positions.ToArray(),
            normals.ToArray(),
            indices.ToArray(),
            materials.ToArray(),
            flags.ToArray(),
            source.Version);

        Vector3 GridPosition(int x, int y, int z) =>
            worldOrigin + new Vector3(x, y, z) * sampleSpacing;

        void EmitEdgeSegments(
            int axis,
            int edgeX,
            int edgeY,
            int edgeZ,
            int edgeLength,
            Span<int> ring)
        {
            for (int offset = 0; offset < edgeLength; offset += minimumCellSamples)
            {
                int x = edgeX + (axis == 0 ? offset : 0);
                int y = edgeY + (axis == 1 ? offset : 0);
                int z = edgeZ + (axis == 2 ? offset : 0);

                if (!OwnsEdge(x, y, z, core))
                    continue;

                var edgeKey = new EdgeKey(x, y, z, (byte)axis);
                if (!emittedEdges.Add(edgeKey))
                    continue;

                int endX = x + (axis == 0 ? minimumCellSamples : 0);
                int endY = y + (axis == 1 ? minimumCellSamples : 0);
                int endZ = z + (axis == 2 ? minimumCellSamples : 0);
                float a = source.GetDensity(x, y, z);
                float b = source.GetDensity(endX, endY, endZ);
                bool startSolid = a > 0f;
                if (startSolid == (b > 0f))
                    continue;

                int ringCount = GetAdjacentVertices(
                    hierarchy, vertexByLeaf, axis,
                    x, y, z, minimumCellSamples, ring);

                if (ringCount < 3)
                {
                    missingIncidentRing = true;
                    continue;
                }

                int solidX = x + (!startSolid && axis == 0 ? minimumCellSamples : 0);
                int solidY = y + (!startSolid && axis == 1 ? minimumCellSamples : 0);
                int solidZ = z + (!startSolid && axis == 2 ? minimumCellSamples : 0);

                ushort material = source.GetMaterialId(
                    solidX, solidY, solidZ, knownSolid: true);
                if (material == 0)
                    material = 1;
                ushort triangleFlags = source.GetFlags(solidX, solidY, solidZ);

                if (ringCount == 3)
                {
                    AddTriangle(
                        ring[0], ring[1], ring[2],
                        material, triangleFlags, startSolid,
                        indices, materials, flags);
                }
                else
                {
                    AddQuad(
                        ring[0], ring[1], ring[2], ring[3],
                        material, triangleFlags, startSolid,
                        indices, materials, flags);
                }
            }
        }
    }


    private static bool OwnsEdge(
        int x,
        int y,
        int z,
        in TerrainSampleBounds core) =>
        x >= core.MinX && x < core.MaxX &&
        y >= core.MinY && y < core.MaxY &&
        z >= core.MinZ && z < core.MaxZ;

    internal static int GetAdjacentVertices(
        TerrainHierarchyBuildResult hierarchy,
        Dictionary<TerrainSourceNodeKey, int> vertexByLeaf,
        int axis,
        int x,
        int y,
        int z,
        int segmentLength,
        Span<int> ring)
    {
        int half = segmentLength >> 1;
        int midpointX = x + (axis == 0 ? half : 0);
        int midpointY = y + (axis == 1 ? half : 0);
        int midpointZ = z + (axis == 2 ? half : 0);
        int count = 0;

        // Match the four cells incident to the primal edge. Using +1 here
        // skips the immediate positive-side cells and pulls unrelated leaves
        // into the transition ring, creating stretched and duplicated faces.
        if (axis == 0)
        {
            count = AppendAdjacent(
                hierarchy, vertexByLeaf, midpointX, y - segmentLength, z - segmentLength, ring, count);
            count = AppendAdjacent(
                hierarchy, vertexByLeaf, midpointX, y, z - segmentLength, ring, count);
            count = AppendAdjacent(
                hierarchy, vertexByLeaf, midpointX, y, z, ring, count);
            count = AppendAdjacent(
                hierarchy, vertexByLeaf, midpointX, y - segmentLength, z, ring, count);
        }
        else if (axis == 1)
        {
            count = AppendAdjacent(
                hierarchy, vertexByLeaf, x - segmentLength, midpointY, z - segmentLength, ring, count);
            count = AppendAdjacent(
                hierarchy, vertexByLeaf, x - segmentLength, midpointY, z, ring, count);
            count = AppendAdjacent(
                hierarchy, vertexByLeaf, x, midpointY, z, ring, count);
            count = AppendAdjacent(
                hierarchy, vertexByLeaf, x, midpointY, z - segmentLength, ring, count);
        }
        else
        {
            count = AppendAdjacent(
                hierarchy, vertexByLeaf, x - segmentLength, y - segmentLength, midpointZ, ring, count);
            count = AppendAdjacent(
                hierarchy, vertexByLeaf, x, y - segmentLength, midpointZ, ring, count);
            count = AppendAdjacent(
                hierarchy, vertexByLeaf, x, y, midpointZ, ring, count);
            count = AppendAdjacent(
                hierarchy, vertexByLeaf, x - segmentLength, y, midpointZ, ring, count);
        }

        if (count > 1 && ring[0] == ring[count - 1])
            count--;

        return count;
    }

    private static int AppendAdjacent(
        TerrainHierarchyBuildResult hierarchy,
        Dictionary<TerrainSourceNodeKey, int> vertexByLeaf,
        int x,
        int y,
        int z,
        Span<int> ring,
        int count)
    {
        if (!hierarchy.TryGetLeafAt(x, y, z, out TerrainNodeSummary leaf) ||
            !vertexByLeaf.TryGetValue(leaf.Key, out int vertex))
            return count;

        // Keep one occurrence of each dual vertex, preserving cyclic ring order.
        for (int i = 0; i < count; i++)
            if (ring[i] == vertex)
                return count;

        ring[count++] = vertex;
        return count;
    }

    private static void AddTriangle(
        int a,
        int b,
        int c,
        ushort material,
        ushort flags,
        bool startSolid,
        List<uint> indices,
        List<ushort> materials,
        List<ushort> triangleFlags)
    {
        if (startSolid)
        {
            indices.Add((uint)a);
            indices.Add((uint)b);
            indices.Add((uint)c);
        }
        else
        {
            indices.Add((uint)a);
            indices.Add((uint)c);
            indices.Add((uint)b);
        }

        materials.Add(material);
        triangleFlags.Add(flags);
    }

    private static void AddQuad(
        int a,
        int b,
        int c,
        int d,
        ushort material,
        ushort flags,
        bool startSolid,
        List<uint> indices,
        List<ushort> materials,
        List<ushort> triangleFlags)
    {
        if (startSolid)
        {
            AddTriangle(a, b, c, material, flags, true, indices, materials, triangleFlags);
            AddTriangle(a, c, d, material, flags, true, indices, materials, triangleFlags);
        }
        else
        {
            AddTriangle(a, d, c, material, flags, false, indices, materials, triangleFlags);
            AddTriangle(a, c, b, material, flags, false, indices, materials, triangleFlags);
        }
    }

    private static void AddHermiteCrossing(
        in TerrainDensityCorners corners,
        float densityA,
        float densityB,
        Vector3 positionA,
        Vector3 positionB,
        Vector3 localA,
        Vector3 localB,
        float cellMeters,
        Span<Vector3> positions,
        Span<Vector3> normals,
        ref int count)
    {
        if ((densityA > 0f) == (densityB > 0f))
            return;

        float t = Math.Clamp(densityA / (densityA - densityB), 0f, 1f);
        Vector3 position = Vector3.Lerp(positionA, positionB, t);
        Vector3 local = Vector3.Lerp(localA, localB, t);
        Vector3 gradient = corners.Gradient(local.X, local.Y, local.Z, cellMeters);
        Vector3 normal;
        if (gradient.LengthSquared() > 1e-12f)
        {
            normal = Vector3.Normalize(-gradient);
        }
        else
        {
            Vector3 edgeDirection = Vector3.Normalize(positionB - positionA);
            normal = densityA > 0f ? edgeDirection : -edgeDirection;
        }

        positions[count] = position;
        normals[count] = normal;
        count++;
    }
}


internal static class TerrainQefSolver
{
    public static Vector3 Solve(
        ReadOnlySpan<Vector3> points,
        ReadOnlySpan<Vector3> normals,
        Vector3 minimum,
        Vector3 maximum,
        out Vector3 averageNormal)
    {
        if (points.Length == 0 || points.Length != normals.Length)
        {
            averageNormal = Vector3.UnitY;
            return Vector3.Clamp((minimum + maximum) * 0.5f, minimum, maximum);
        }

        double a00 = 0d, a01 = 0d, a02 = 0d;
        double a11 = 0d, a12 = 0d, a22 = 0d;
        double b0 = 0d, b1 = 0d, b2 = 0d;
        Vector3 massPoint = Vector3.Zero;
        Vector3 normalSum = Vector3.Zero;
        int valid = 0;

        for (int i = 0; i < points.Length; i++)
        {
            Vector3 normal = normals[i];
            float lengthSquared = normal.LengthSquared();
            if (lengthSquared <= 1e-12f)
                continue;

            normal /= MathF.Sqrt(lengthSquared);
            Vector3 point = points[i];
            double nx = normal.X, ny = normal.Y, nz = normal.Z;
            double distance = nx * point.X + ny * point.Y + nz * point.Z;

            a00 += nx * nx;
            a01 += nx * ny;
            a02 += nx * nz;
            a11 += ny * ny;
            a12 += ny * nz;
            a22 += nz * nz;
            b0 += nx * distance;
            b1 += ny * distance;
            b2 += nz * distance;
            massPoint += point;
            normalSum += normal;
            valid++;
        }

        if (valid == 0)
        {
            averageNormal = Vector3.UnitY;
            return Vector3.Clamp((minimum + maximum) * 0.5f, minimum, maximum);
        }

        massPoint /= valid;
        averageNormal = normalSum.LengthSquared() > 1e-12f
            ? Vector3.Normalize(normalSum)
            : Vector3.UnitY;

        // Tiny positional regularization selects the Hermite mass point in
        // the unconstrained null-space of plane or crease-only QEF systems.
        double lambda = valid * 1e-5d;
        Span<double> matrix = stackalloc double[12]
        {
            a00 + lambda, a01, a02, b0 + lambda * massPoint.X,
            a01, a11 + lambda, a12, b1 + lambda * massPoint.Y,
            a02, a12, a22 + lambda, b2 + lambda * massPoint.Z
        };

        for (int column = 0; column < 3; column++)
        {
            int pivot = column;
            double pivotMagnitude = Math.Abs(matrix[column * 4 + column]);
            for (int row = column + 1; row < 3; row++)
            {
                double candidate = Math.Abs(matrix[row * 4 + column]);
                if (candidate > pivotMagnitude)
                {
                    pivot = row;
                    pivotMagnitude = candidate;
                }
            }

            if (pivotMagnitude < 1e-14d)
                return Vector3.Clamp(massPoint, minimum, maximum);

            if (pivot != column)
            {
                int a = column * 4;
                int b = pivot * 4;
                for (int c = column; c < 4; c++)
                {
                    double swap = matrix[a + c];
                    matrix[a + c] = matrix[b + c];
                    matrix[b + c] = swap;
                }
            }

            double divisor = matrix[column * 4 + column];
            for (int c = column; c < 4; c++)
                matrix[column * 4 + c] /= divisor;

            for (int row = 0; row < 3; row++)
            {
                if (row == column)
                    continue;

                int rowOffset = row * 4;
                int pivotOffset = column * 4;
                double factor = matrix[rowOffset + column];
                for (int c = column; c < 4; c++)
                    matrix[rowOffset + c] -= factor * matrix[pivotOffset + c];
            }
        }

        Vector3 result = new(
            (float)matrix[3],
            (float)matrix[7],
            (float)matrix[11]);
        return Vector3.Clamp(result, minimum, maximum);
    }
}
