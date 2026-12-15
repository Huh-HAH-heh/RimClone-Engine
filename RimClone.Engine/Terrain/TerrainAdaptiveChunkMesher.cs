using System.Numerics;

namespace RimClone.Engine.Terrain;

/// <summary>
/// Dual-contouring style extraction over adaptive source leaves. A surface leaf
/// contributes one vertex; sign-changing primal edge segments connect the
/// surrounding leaves. Tile borders are forced to the same minimum leaf size.
/// </summary>
internal static class TerrainAdaptiveChunkMesher
{
    private readonly record struct EdgeKey(int X, int Y, int Z, byte Axis);

    public static TerrainSampleBounds GetColumnCoreBounds(
        ITerrainDensityView source,
        TerrainChunkCoord tile)
    {
        int originX = tile.X * TerrainGrid.RenderTileCells;
        int originZ = tile.Z * TerrainGrid.RenderTileCells;

        return new TerrainSampleBounds(
            originX,
            0,
            originZ,
            Math.Min(originX + TerrainGrid.RenderTileCells, source.WidthSamples - 1),
            source.HeightSamples - 1,
            Math.Min(originZ + TerrainGrid.RenderTileCells, source.DepthSamples - 1));
    }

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
        TerrainChunkCoord chunk,
        TerrainSampleBounds? coreBounds = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(hierarchy);

        if (hierarchy.IsStale || hierarchy.SourceVersion != source.Version)
            return null;

        // A node-budget fallback must never silently discard an uncertain region.
        // Use the exact reference mesher for this tile until its source tree fits.
        if (hierarchy.Statistics.BudgetLimitedLeaves > 0)
            return coreBounds.HasValue
                ? BuildColumnReference(source, chunk)
                : TerrainChunkMesher.Build(source, chunk);

        int minimumCellSamples = 1 << hierarchy.MinimumLevel;
        TerrainSampleBounds core = coreBounds ?? GetCoreBounds(source, chunk);
        Vector3 worldOrigin = source.OriginMeters;
        float sampleSpacing = TerrainGrid.SampleSpacingMeters;

        var positions = new List<Vector3>(Math.Max(128, hierarchy.Leaves.Length / 2));
        var normals = new List<Vector3>(positions.Capacity);
        var vertexByLeaf = new Dictionary<TerrainSourceNodeKey, int>(
            Math.Min(hierarchy.Leaves.Length, 16_384));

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

            Vector3 gradient = new(
                (d1 + d2 + d5 + d6 - d0 - d3 - d4 - d7) * 0.25f,
                (d2 + d3 + d6 + d7 - d0 - d1 - d4 - d5) * 0.25f,
                (d4 + d5 + d6 + d7 - d0 - d1 - d2 - d3) * 0.25f);

            Vector3 normal = gradient.LengthSquared() > 1e-12f
                ? Vector3.Normalize(-gradient)
                : Vector3.UnitY;

            int vertexIndex = positions.Count;
            positions.Add(sum / crossings);
            normals.Add(normal);
            vertexByLeaf.Add(leaf.Key, vertexIndex);
        }

        if (positions.Count == 0)
            return null;

        var emittedEdges = new HashSet<EdgeKey>();
        var indices = new List<uint>(positions.Count * 6);
        var materials = new List<ushort>(positions.Count * 2);
        var flags = new List<ushort>(positions.Count * 2);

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
                    size);

            for (int xSide = 0; xSide <= size; xSide += size)
            for (int zSide = 0; zSide <= size; zSide += size)
                EmitEdgeSegments(
                    1,
                    leaf.Key.X + xSide,
                    leaf.Key.Y,
                    leaf.Key.Z + zSide,
                    size);

            for (int xSide = 0; xSide <= size; xSide += size)
            for (int ySide = 0; ySide <= size; ySide += size)
                EmitEdgeSegments(
                    2,
                    leaf.Key.X + xSide,
                    leaf.Key.Y + ySide,
                    leaf.Key.Z,
                    size);
        }

        if (indices.Count == 0)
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
            int edgeLength)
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

                Span<int> ring = stackalloc int[4];
                int ringCount = GetAdjacentVertices(
                    hierarchy, vertexByLeaf, axis,
                    x, y, z, minimumCellSamples, ring);

                if (ringCount < 3)
                    continue;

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


    private static TerrainSurfacePacket? BuildColumnReference(
        TerrainTileSnapshot source,
        TerrainChunkCoord column)
    {
        int tileCountY = (source.HeightSamples - 1 + TerrainGrid.RenderTileCells - 1) /
            TerrainGrid.RenderTileCells;

        var positions = new List<Vector3>(4096);
        var normals = new List<Vector3>(4096);
        var indices = new List<uint>(8192);
        var materials = new List<ushort>(4096);
        var flags = new List<ushort>(4096);

        for (int y = 0; y < tileCountY; y++)
        {
            TerrainSurfacePacket? part = TerrainChunkMesher.Build(
                source, new TerrainChunkCoord(column.X, y, column.Z));
            if (part is null)
                continue;

            uint vertexOffset = (uint)positions.Count;
            positions.AddRange(part.Positions);
            normals.AddRange(part.Normals);

            foreach (uint index in part.Indices)
                indices.Add(index + vertexOffset);

            materials.AddRange(part.MaterialIds);
            flags.AddRange(part.Flags);
        }

        return indices.Count == 0
            ? null
            : new TerrainSurfacePacket(
                new TerrainChunkCoord(column.X, 0, column.Z),
                positions.ToArray(),
                normals.ToArray(),
                indices.ToArray(),
                materials.ToArray(),
                flags.ToArray(),
                source.Version);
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
                hierarchy, vertexByLeaf, midpointX, y - 1, z - 1, ring, count);
            count = AppendAdjacent(
                hierarchy, vertexByLeaf, midpointX, y, z - 1, ring, count);
            count = AppendAdjacent(
                hierarchy, vertexByLeaf, midpointX, y, z, ring, count);
            count = AppendAdjacent(
                hierarchy, vertexByLeaf, midpointX, y - 1, z, ring, count);
        }
        else if (axis == 1)
        {
            count = AppendAdjacent(
                hierarchy, vertexByLeaf, x - 1, midpointY, z - 1, ring, count);
            count = AppendAdjacent(
                hierarchy, vertexByLeaf, x - 1, midpointY, z, ring, count);
            count = AppendAdjacent(
                hierarchy, vertexByLeaf, x, midpointY, z, ring, count);
            count = AppendAdjacent(
                hierarchy, vertexByLeaf, x, midpointY, z - 1, ring, count);
        }
        else
        {
            count = AppendAdjacent(
                hierarchy, vertexByLeaf, x - 1, y - 1, midpointZ, ring, count);
            count = AppendAdjacent(
                hierarchy, vertexByLeaf, x, y - 1, midpointZ, ring, count);
            count = AppendAdjacent(
                hierarchy, vertexByLeaf, x, y, midpointZ, ring, count);
            count = AppendAdjacent(
                hierarchy, vertexByLeaf, x - 1, y, midpointZ, ring, count);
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
