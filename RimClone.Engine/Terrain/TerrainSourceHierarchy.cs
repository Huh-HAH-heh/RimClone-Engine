namespace RimClone.Engine.Terrain;

internal static class TerrainSourceHierarchy
{
    public static TerrainHierarchyBuildResult Build(
        TerrainWorldData world,
        in TerrainSampleBounds requestedBounds,
        int maxNodeCount = 8_192,
        int minimumLevel = 0)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (maxNodeCount < 1)
            throw new ArgumentOutOfRangeException(nameof(maxNodeCount));
        if (minimumLevel is < 0 or > 30)
            throw new ArgumentOutOfRangeException(nameof(minimumLevel));

        TerrainSampleBounds query = ClipToWorld(world, requestedBounds);
        if (query.IsEmpty ||
            query.MinX == query.MaxX ||
            query.MinY == query.MaxY ||
            query.MinZ == query.MaxZ)
        {
            return new TerrainHierarchyBuildResult(
                [],
                new TerrainHierarchyStatistics(0, 0, 0, 0, 0, 0, 0, 0),
                world.Version,
                false);
        }

        int span = Math.Max(
            query.MaxX - query.MinX,
            Math.Max(query.MaxY - query.MinY, query.MaxZ - query.MinZ));
        int rootLevel = CeilingLog2(span);
        int rootX, rootY, rootZ, rootSize;

        // Node addresses are globally aligned, so overlapping queries produce
        // the same cache key for the same source-space region.
        while (true)
        {
            rootSize = 1 << rootLevel;
            rootX = query.MinX / rootSize * rootSize;
            rootY = query.MinY / rootSize * rootSize;
            rootZ = query.MinZ / rootSize * rootSize;

            if ((long)rootX + rootSize >= query.MaxX &&
                (long)rootY + rootSize >= query.MaxY &&
                (long)rootZ + rootSize >= query.MaxZ)
                break;

            rootLevel++;
        }

        TerrainSourceNodeKey root = new(
            rootX, rootY, rootZ, (byte)rootLevel);

        // TerrainWorldData's sparse dictionary is main-thread-owned. Build
        // summaries on that owner thread, never concurrently with edits.
        long sourceVersion = world.Version;
        var pending = new Stack<TerrainSourceNodeKey>(Math.Min(maxNodeCount, 256));
        var leaves = new List<TerrainNodeSummary>(Math.Min(maxNodeCount, 256));
        pending.Push(root);

        int generatedNodes = 1;
        int provenSolid = 0;
        int provenAir = 0;
        int surfaceCandidates = 0;
        int uncertain = 0;
        int budgetLimited = 0;
        int finestLevel = rootLevel;

        while (pending.Count > 0)
        {
            TerrainSourceNodeKey key = pending.Pop();
            if (!TryGetNodeBounds(world, query, key, out TerrainSampleBounds nodeBounds))
                continue;

            TerrainNodeSummary summary = TerrainFieldBounds.Classify(
                world, key, nodeBounds, sourceVersion);
            bool needsRefinement =
                summary.Classification is TerrainNodeClassification.SurfaceCandidate or
                    TerrainNodeClassification.Uncertain;

            if (needsRefinement && key.Level > minimumLevel)
            {
                int childCount = CountIntersectingChildren(world, query, key);
                if (childCount > 0 && generatedNodes + childCount <= maxNodeCount)
                {
                    PushIntersectingChildren(world, query, key, pending);
                    generatedNodes += childCount;
                    continue;
                }

                if (childCount > 0)
                {
                    summary = summary with
                    {
                        RefinementReason = summary.RefinementReason |
                                           TerrainNodeRefinementReason.NodeBudget
                    };
                    budgetLimited++;
                }
            }

            leaves.Add(summary);
            finestLevel = Math.Min(finestLevel, key.Level);

            switch (summary.Classification)
            {
                case TerrainNodeClassification.ProvenSolid:
                    provenSolid++;
                    break;
                case TerrainNodeClassification.ProvenAir:
                    provenAir++;
                    break;
                case TerrainNodeClassification.SurfaceCandidate:
                    surfaceCandidates++;
                    break;
                default:
                    uncertain++;
                    break;
            }
        }

        long completedVersion = world.Version;
        var statistics = new TerrainHierarchyStatistics(
            generatedNodes, leaves.Count, provenSolid, provenAir,
            surfaceCandidates, uncertain, budgetLimited,
            leaves.Count == 0 ? 0 : finestLevel);

        return new TerrainHierarchyBuildResult(
            leaves.ToArray(), statistics, sourceVersion,
            sourceVersion != completedVersion);
    }

    private static int CeilingLog2(int value)
    {
        int level = 0;
        int size = 1;
        while (size < value)
        {
            size <<= 1;
            level++;
        }

        return level;
    }

    private static TerrainSampleBounds ClipToWorld(
        TerrainWorldData world,
        in TerrainSampleBounds requested)
    {
        if (requested.IsEmpty ||
            requested.MaxX < 0 || requested.MaxY < 0 || requested.MaxZ < 0 ||
            requested.MinX >= world.WidthSamples ||
            requested.MinY >= world.HeightSamples ||
            requested.MinZ >= world.DepthSamples)
            return TerrainSampleBounds.Empty;

        return new TerrainSampleBounds(
            Math.Clamp(requested.MinX, 0, world.WidthSamples - 1),
            Math.Clamp(requested.MinY, 0, world.HeightSamples - 1),
            Math.Clamp(requested.MinZ, 0, world.DepthSamples - 1),
            Math.Clamp(requested.MaxX, 0, world.WidthSamples - 1),
            Math.Clamp(requested.MaxY, 0, world.HeightSamples - 1),
            Math.Clamp(requested.MaxZ, 0, world.DepthSamples - 1));
    }

    private static bool TryGetNodeBounds(
        TerrainWorldData world,
        in TerrainSampleBounds query,
        in TerrainSourceNodeKey key,
        out TerrainSampleBounds bounds)
    {
        int size = key.IntervalSize;
        int minX = Math.Max(key.X, query.MinX);
        int minY = Math.Max(key.Y, query.MinY);
        int minZ = Math.Max(key.Z, query.MinZ);
        int maxX = (int)Math.Min((long)key.X + size, Math.Min(query.MaxX, world.WidthSamples - 1));
        int maxY = (int)Math.Min((long)key.Y + size, Math.Min(query.MaxY, world.HeightSamples - 1));
        int maxZ = (int)Math.Min((long)key.Z + size, Math.Min(query.MaxZ, world.DepthSamples - 1));

        if (maxX <= minX || maxY <= minY || maxZ <= minZ)
        {
            bounds = TerrainSampleBounds.Empty;
            return false;
        }

        bounds = new TerrainSampleBounds(minX, minY, minZ, maxX, maxY, maxZ);
        return true;
    }

    private static int CountIntersectingChildren(
        TerrainWorldData world,
        in TerrainSampleBounds query,
        in TerrainSourceNodeKey parent)
    {
        int childLevel = parent.Level - 1;
        int half = 1 << childLevel;
        int count = 0;

        for (int z = 0; z < 2; z++)
        for (int y = 0; y < 2; y++)
        for (int x = 0; x < 2; x++)
        {
            var child = new TerrainSourceNodeKey(
                parent.X + x * half, parent.Y + y * half,
                parent.Z + z * half, (byte)childLevel);

            if (TryGetNodeBounds(world, query, child, out _))
                count++;
        }

        return count;
    }

    private static void PushIntersectingChildren(
        TerrainWorldData world,
        in TerrainSampleBounds query,
        in TerrainSourceNodeKey parent,
        Stack<TerrainSourceNodeKey> pending)
    {
        int childLevel = parent.Level - 1;
        int half = 1 << childLevel;

        for (int z = 1; z >= 0; z--)
        for (int y = 1; y >= 0; y--)
        for (int x = 1; x >= 0; x--)
        {
            var child = new TerrainSourceNodeKey(
                parent.X + x * half, parent.Y + y * half,
                parent.Z + z * half, (byte)childLevel);

            if (TryGetNodeBounds(world, query, child, out _))
                pending.Push(child);
        }
    }
}
