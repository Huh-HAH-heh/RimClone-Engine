using System.Collections.Concurrent;
using System.Numerics;
using System.Threading;

namespace RimClone.Engine.Terrain;

internal static class TerrainSourceHierarchy
{
    private const int FeatureProbeSpanSamples = 4;
    private const int SurfaceProbeSpanSamples = 4;

    public static TerrainHierarchyBuildResult Build(
        ITerrainDensityView source,
        in TerrainSampleBounds requestedBounds,
        int maxNodeCount = 32_768,
        int minimumLevel = TerrainGrid.AdaptiveMinimumLevel,
        float maximumInterpolationErrorMeters = 0.35f,
        TerrainSampleBounds? forceFineTileBounds = null,
        SharedNodeCache? sharedNodeCache = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (maxNodeCount < 1)
            throw new ArgumentOutOfRangeException(nameof(maxNodeCount));
        if (minimumLevel is < 0 or > 30)
            throw new ArgumentOutOfRangeException(nameof(minimumLevel));
        if (!float.IsFinite(maximumInterpolationErrorMeters) ||
            maximumInterpolationErrorMeters < 0f)
            throw new ArgumentOutOfRangeException(nameof(maximumInterpolationErrorMeters));

        TerrainSampleBounds query = ClipToWorld(source, requestedBounds);
        if (query.IsEmpty ||
            query.MinX == query.MaxX ||
            query.MinY == query.MaxY ||
            query.MinZ == query.MaxZ)
        {
            return new TerrainHierarchyBuildResult(
                [],
                [],
                new TerrainHierarchyStatistics(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0f),
                source.Version,
                false,
                default,
                minimumLevel);
        }

        // Every tile traverses the same dyadic root for the entire world.
        // Query bounds only limit traversal; they never change node identity.
        int worldSpan = Math.Max(
            source.WidthSamples - 1,
            Math.Max(source.HeightSamples - 1, source.DepthSamples - 1));
        int rootLevel = CeilingLog2(worldSpan);
        TerrainSourceNodeKey root = new(0, 0, 0, (byte)rootLevel);

        long sourceVersion = source.Version;
        var pending = new Stack<TerrainSourceNodeKey>(Math.Min(maxNodeCount, 256));
        var leaves = new List<TerrainNodeSummary>(Math.Min(maxNodeCount, 256));
        var densityCornerData = new List<TerrainDensityCorners>(Math.Min(maxNodeCount, 256));
        pending.Push(root);

        int generatedNodes = 1;
        int provenSolid = 0;
        int provenAir = 0;
        int surfaceCandidates = 0;
        int uncertain = 0;
        int budgetLimited = 0;
        int finestLevel = rootLevel;
        long storedCornerValues = 0;
        float maxObservedError = 0f;
        int minimumCellSamples = 1 << minimumLevel;

        while (pending.Count > 0)
        {
            TerrainSourceNodeKey key = pending.Pop();
            if (!TryGetNodeBounds(source, query, key, out _))
                continue;

            // Large global ancestors are evaluated once per build window and
            // reused by all overlapping tile queries. Fine nodes remain local.
            CachedNodeEvaluation evaluation = sharedNodeCache is null
                ? EvaluateNode(source, key, sourceVersion)
                : sharedNodeCache.GetOrAdd(source, key, sourceVersion);
            TerrainNodeSummary summary = evaluation.Summary;

            if (summary.Classification is TerrainNodeClassification.ProvenSolid or
                TerrainNodeClassification.ProvenAir)
            {
                leaves.Add(summary);
                finestLevel = Math.Min(finestLevel, key.Level);
                if (summary.Classification == TerrainNodeClassification.ProvenSolid)
                    provenSolid++;
                else
                    provenAir++;
                continue;
            }

            TerrainAdaptiveSampleAnalysis analysis = evaluation.Analysis;
            maxObservedError = Math.Max(maxObservedError, analysis.MaxSurfaceErrorMeters);

            bool edited = (summary.RefinementReason &
                           TerrainNodeRefinementReason.EditedData) != 0;
            bool materialBoundary = analysis.HasMaterialBoundary;
            bool potentialFeature =
                (summary.RefinementReason &
                 (TerrainNodeRefinementReason.PotentialCave |
                  TerrainNodeRefinementReason.PotentialCliff)) != 0;
            bool featureNeedsProbeRefinement =
                potentialFeature &&
                key.IntervalSize > FeatureProbeSpanSamples;
            bool surfaceProbeRefinement =
                (summary.RefinementReason &
                 TerrainNodeRefinementReason.PotentialSurfaceBand) != 0 &&
                key.IntervalSize > SurfaceProbeSpanSamples;

            bool exceedsError =
                analysis.MaxSurfaceErrorMeters > maximumInterpolationErrorMeters ||
                analysis.SignMismatch;
            bool nearZero =
                analysis.NearestSurfaceDistance <= maximumInterpolationErrorMeters + 0.2f;
            bool nearZeroWithoutCrossing =
                nearZero && !analysis.HasMixedSigns && !analysis.SignMismatch;
            bool hasObservedSurface = analysis.HasMixedSigns || analysis.SignMismatch || nearZero;

            // A smooth, sign-uniform node far from zero is stored as one solid/air
            // leaf. This is field compression, not post-mesh polygon reduction.
            bool canCollapse =
                !edited &&
                !materialBoundary &&
                (!potentialFeature ||
                 key.IntervalSize <= FeatureProbeSpanSamples) &&
                !analysis.HasMixedSigns &&
                !analysis.SignMismatch &&
                analysis.NearestSurfaceDistance >
                    analysis.MaxDensityResidual + maximumInterpolationErrorMeters;

            if (canCollapse)
            {
                bool solid = analysis.MinDensity > 0f;
                summary = summary with
                {
                    Classification = solid
                        ? TerrainNodeClassification.ProvenSolid
                        : TerrainNodeClassification.ProvenAir,
                    UniformDensity = TerrainWorldData.QuantizeDensity(
                        solid ? analysis.MinDensity : analysis.MaxDensity)
                };

                leaves.Add(summary);
                finestLevel = Math.Min(finestLevel, key.Level);
                if (solid)
                    provenSolid++;
                else
                    provenAir++;
                continue;
            }

            bool boundaryNeedsRefinement =
                hasObservedSurface &&
                forceFineTileBounds is TerrainSampleBounds coreBounds &&
                TouchesTileBoundary(key, coreBounds, minimumCellSamples);

            bool needsRefinement =
                summary.Classification is TerrainNodeClassification.SurfaceCandidate or
                    TerrainNodeClassification.Uncertain;

            bool refine = needsRefinement &&
                          key.Level > minimumLevel &&
                          (edited ||
                           materialBoundary ||
                           featureNeedsProbeRefinement ||
                           surfaceProbeRefinement ||
                           boundaryNeedsRefinement ||
                           nearZeroWithoutCrossing ||
                           exceedsError);

            if (refine)
            {
                int childCount = CountIntersectingChildren(source, query, key);
                if (childCount > 0 && generatedNodes + childCount <= maxNodeCount)
                {
                    PushIntersectingChildren(source, query, key, pending);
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
            else if (needsRefinement &&
                     key.Level == minimumLevel &&
                     (exceedsError || edited || materialBoundary ||
                      featureNeedsProbeRefinement || surfaceProbeRefinement ||
                      boundaryNeedsRefinement || nearZeroWithoutCrossing))
            {
                summary = summary with
                {
                    RefinementReason = summary.RefinementReason |
                                       TerrainNodeRefinementReason.MinimumResolution
                };
            }

            if (summary.HasSurfaceData)
            {
                summary = summary with
                {
                    DensityCornerIndex = densityCornerData.Count
                };
                densityCornerData.Add(analysis.Corners);
                storedCornerValues += 8;
            }

            leaves.Add(summary);
            finestLevel = Math.Min(finestLevel, key.Level);

            if (summary.Classification == TerrainNodeClassification.SurfaceCandidate)
                surfaceCandidates++;
            else
                uncertain++;
        }

        long completedVersion = source.Version;
        long denseEquivalentSamples =
            (long)(query.MaxX - query.MinX + 1) *
            (query.MaxY - query.MinY + 1) *
            (query.MaxZ - query.MinZ + 1);

        var statistics = new TerrainHierarchyStatistics(
            generatedNodes,
            leaves.Count,
            provenSolid,
            provenAir,
            surfaceCandidates,
            uncertain,
            budgetLimited,
            leaves.Count == 0 ? 0 : finestLevel,
            storedCornerValues,
            denseEquivalentSamples,
            maxObservedError);

        return new TerrainHierarchyBuildResult(
            leaves.ToArray(),
            densityCornerData.ToArray(),
            statistics,
            sourceVersion,
            sourceVersion != completedVersion,
            root,
            minimumLevel);
    }

    internal static bool TryClassifyUniformForLod(
        ITerrainDensityView source,
        in TerrainSourceNodeKey key,
        out short uniformDensity,
        out bool conservativeProof)
    {
        ArgumentNullException.ThrowIfNull(source);
        uniformDensity = 0;
        conservativeProof = false;

        int size = key.IntervalSize;
        if (key.X < 0 || key.Y < 0 || key.Z < 0 ||
            key.X + size > source.WidthSamples - 1 ||
            key.Y + size > source.HeightSamples - 1 ||
            key.Z + size > source.DepthSamples - 1)
            return false;

        CachedNodeEvaluation evaluation = EvaluateNode(source, key, source.Version);
        TerrainNodeSummary summary = evaluation.Summary;
        if (summary.Classification is TerrainNodeClassification.ProvenSolid or
            TerrainNodeClassification.ProvenAir)
        {
            uniformDensity = summary.UniformDensity;
            conservativeProof = true;
            return true;
        }

        TerrainAdaptiveSampleAnalysis analysis = evaluation.Analysis;
        bool edited = (summary.RefinementReason &
                       TerrainNodeRefinementReason.EditedData) != 0;
        bool potentialFeature = (summary.RefinementReason &
            (TerrainNodeRefinementReason.PotentialCave |
             TerrainNodeRefinementReason.PotentialCliff)) != 0;

        bool canCollapse =
            !edited &&
            !analysis.HasMaterialBoundary &&
            (!potentialFeature || size <= FeatureProbeSpanSamples) &&
            !analysis.HasMixedSigns &&
            !analysis.SignMismatch &&
            analysis.NearestSurfaceDistance > analysis.MaxDensityResidual + 0.35f;

        if (!canCollapse)
            return false;

        uniformDensity = TerrainWorldData.QuantizeDensity(
            analysis.MinDensity > 0f
                ? analysis.MinDensity
                : analysis.MaxDensity);
        return true;
    }

    private static CachedNodeEvaluation EvaluateNode(
        ITerrainDensityView source,
        in TerrainSourceNodeKey key,
        long sourceVersion)
    {
        // Classification uses complete global node bounds, not the clipped tile query.
        TerrainSampleBounds nodeBounds = GetWorldNodeBounds(source, key);
        TerrainNodeSummary summary = TerrainFieldBounds.Classify(
            source, key, nodeBounds, sourceVersion);

        if (summary.Classification is TerrainNodeClassification.ProvenSolid or
            TerrainNodeClassification.ProvenAir)
            return new CachedNodeEvaluation(summary, default);

        TerrainAdaptiveSampleAnalysis analysis = AnalyzeNode(source, key);
        summary = summary with
        {
            RefinementReason = summary.RefinementReason |
                (analysis.HasMaterialBoundary
                    ? TerrainNodeRefinementReason.MaterialBoundary
                    : TerrainNodeRefinementReason.None)
        };
        return new CachedNodeEvaluation(summary, analysis);
    }

    internal sealed class SharedNodeCache
    {
        private const byte MinimumSharedLevel = 6;
        private readonly int _maximumEntries;
        private readonly ConcurrentDictionary<NodeCacheKey, Lazy<CachedNodeEvaluation>> _nodes = new();
        private readonly ConcurrentQueue<NodeCacheKey> _insertionOrder = new();
        private long _hits;
        private long _misses;
        private int _trimming;

        internal int Count => _nodes.Count;
        internal long Hits => Interlocked.Read(ref _hits);
        internal long Misses => Interlocked.Read(ref _misses);

        public SharedNodeCache(int maximumEntries = 131_072)
        {
            if (maximumEntries < 1)
                throw new ArgumentOutOfRangeException(nameof(maximumEntries));
            _maximumEntries = maximumEntries;
        }

        internal CachedNodeEvaluation GetOrAdd(
            ITerrainDensityView source,
            in TerrainSourceNodeKey key,
            long sourceVersion)
        {
            // Only ancestors shared by multiple render tiles enter the cache.
            // Edited nodes remain snapshot-local because their page overrides differ.
            if (key.Level < MinimumSharedLevel || source.IntersectsStoredBlocks(key))
                return EvaluateNode(source, key, sourceVersion);

            var cacheKey = new NodeCacheKey(sourceVersion, key);
            if (_nodes.TryGetValue(cacheKey, out Lazy<CachedNodeEvaluation>? cached))
            {
                Interlocked.Increment(ref _hits);
                return cached.Value;
            }

            TerrainSourceNodeKey node = key;
            var candidate = new Lazy<CachedNodeEvaluation>(
                () => EvaluateNode(source, node, sourceVersion),
                LazyThreadSafetyMode.ExecutionAndPublication);
            Lazy<CachedNodeEvaluation> actual = _nodes.GetOrAdd(cacheKey, candidate);
            if (ReferenceEquals(actual, candidate))
            {
                Interlocked.Increment(ref _misses);
                _insertionOrder.Enqueue(cacheKey);
                Trim();
            }
            else
            {
                Interlocked.Increment(ref _hits);
            }

            return actual.Value;
        }

        private void Trim()
        {
            if (_nodes.Count <= _maximumEntries ||
                Interlocked.CompareExchange(ref _trimming, 1, 0) != 0)
                return;

            try
            {
                int excess = _nodes.Count - _maximumEntries;
                while (excess > 0 &&
                       _insertionOrder.TryDequeue(out NodeCacheKey oldest))
                {
                    if (_nodes.TryRemove(oldest, out _))
                        excess--;
                }
            }
            finally
            {
                Volatile.Write(ref _trimming, 0);
            }
        }

        private readonly record struct NodeCacheKey(
            long SourceVersion,
            TerrainSourceNodeKey Node);
    }

    internal readonly record struct CachedNodeEvaluation(
        TerrainNodeSummary Summary,
        TerrainAdaptiveSampleAnalysis Analysis);

    internal readonly record struct TerrainAdaptiveSampleAnalysis(
        TerrainDensityCorners Corners,
        float MaxSurfaceErrorMeters,
        float MaxDensityResidual,
        bool SignMismatch,
        bool HasMaterialBoundary,
        float MinDensity,
        float MaxDensity,
        bool HasMixedSigns,
        float NearestSurfaceDistance);

    private static TerrainAdaptiveSampleAnalysis AnalyzeNode(
        ITerrainDensityView source,
        in TerrainSourceNodeKey key)
    {
        int size = key.IntervalSize;
        float spacing = TerrainGrid.SampleSpacingMeters;
        bool hasStoredData = source.IntersectsStoredBlocks(key);

        float d000 = source.GetDensity(key.X, key.Y, key.Z);
        float d100 = source.GetDensity(key.X + size, key.Y, key.Z);
        float d110 = source.GetDensity(key.X + size, key.Y + size, key.Z);
        float d010 = source.GetDensity(key.X, key.Y + size, key.Z);
        float d001 = source.GetDensity(key.X, key.Y, key.Z + size);
        float d101 = source.GetDensity(key.X + size, key.Y, key.Z + size);
        float d111 = source.GetDensity(key.X + size, key.Y + size, key.Z + size);
        float d011 = source.GetDensity(key.X, key.Y + size, key.Z + size);

        var corners = new TerrainDensityCorners(
            TerrainWorldData.QuantizeDensity(d000),
            TerrainWorldData.QuantizeDensity(d100),
            TerrainWorldData.QuantizeDensity(d110),
            TerrainWorldData.QuantizeDensity(d010),
            TerrainWorldData.QuantizeDensity(d001),
            TerrainWorldData.QuantizeDensity(d101),
            TerrainWorldData.QuantizeDensity(d111),
            TerrainWorldData.QuantizeDensity(d011));

        float maxSurfaceError = 0f;
        float maxDensityResidual = 0f;
        float minDensity = Math.Min(
            Math.Min(Math.Min(d000, d100), Math.Min(d110, d010)),
            Math.Min(Math.Min(d001, d101), Math.Min(d111, d011)));
        float maxDensity = Math.Max(
            Math.Max(Math.Max(d000, d100), Math.Max(d110, d010)),
            Math.Max(Math.Max(d001, d101), Math.Max(d111, d011)));
        bool signMismatch = false;
        bool hasMaterialBoundary = false;
        ushort firstMaterial = 0;
        ushort firstFlags = 0;
        bool hasSolidMetadata = false;

        if (size >= 2)
        {
            for (int iz = 1; iz <= 3; iz++)
            for (int iy = 1; iy <= 3; iy++)
            for (int ix = 1; ix <= 3; ix++)
            {
                float tx = ix * 0.25f;
                float ty = iy * 0.25f;
                float tz = iz * 0.25f;
                float sampleX = key.X + size * tx;
                float sampleY = key.Y + size * ty;
                float sampleZ = key.Z + size * tz;

                float actual;
                ushort material;
                ushort flags;
                if (hasStoredData)
                {
                    int x = (int)MathF.Round(sampleX);
                    int y = (int)MathF.Round(sampleY);
                    int z = (int)MathF.Round(sampleZ);
                    actual = source.GetDensity(x, y, z);
                    material = actual > 0f
                        ? source.GetMaterialId(x, y, z, knownSolid: true)
                        : (ushort)0;
                    flags = actual > 0f ? source.GetFlags(x, y, z) : (ushort)0;
                }
                else if (sampleX < 0f || sampleX > source.WidthSamples - 1 ||
                         sampleY < 0f || sampleY > source.HeightSamples - 1 ||
                         sampleZ < 0f || sampleZ > source.DepthSamples - 1)
                {
                    actual = sampleY < 0f ? 8f : -1f;
                    material = 0;
                    flags = 0;
                }
                else
                {
                    Vector3 worldPosition = source.OriginMeters +
                        new Vector3(sampleX, sampleY, sampleZ) * spacing;
                    actual = TerrainDensitySource.GetDensity(
                        worldPosition, source.OriginMeters,
                        source.WidthMeters, source.DepthMeters);
                    material = actual > 0f
                        ? TerrainDensitySource.GetMaterialId(
                            worldPosition, source.OriginMeters,
                            source.WidthMeters, source.DepthMeters)
                        : (ushort)0;
                    flags = 0;
                }

                float interpolated = corners.Evaluate(tx, ty, tz);
                maxDensityResidual = Math.Max(
                    maxDensityResidual, MathF.Abs(actual - interpolated));
                minDensity = Math.Min(minDensity, actual);
                maxDensity = Math.Max(maxDensity, actual);
                float surfaceError = corners.SurfaceError(
                    actual, interpolated, tx, ty, tz, size * spacing);
                maxSurfaceError = Math.Max(maxSurfaceError, surfaceError);

                if ((actual > 0f) != (interpolated > 0f))
                    signMismatch = true;

                if (actual <= 0f)
                    continue;

                if (hasSolidMetadata &&
                    (material != firstMaterial || flags != firstFlags))
                    hasMaterialBoundary = true;
                else if (!hasSolidMetadata)
                {
                    firstMaterial = material;
                    firstFlags = flags;
                    hasSolidMetadata = true;
                }
            }
        
            // A 3x3x3 lattice can alias narrow height-field depressions and
            // ridges: all 27 probes may have one sign while a real surface
            // crosses the cell between them. Add an interleaved X/Z lattice
            // for the camera LOD classifier's 32-128 m nodes. This is still
            // far cheaper than capturing a full Transvoxel sample volume.
            if (size is >= 32 and <= 128 &&
                (minDensity > 0f || maxDensity <= 0f))
            {
                Span<float> offsets = stackalloc float[4]
                    { 0.125f, 0.375f, 0.625f, 0.875f };

                for (int iy = 1; iy <= 3; iy++)
                {
                    float ty = iy * 0.25f;
                    float sampleY = key.Y + size * ty;
                    int y = (int)MathF.Round(sampleY);

                    for (int iz = 0; iz < offsets.Length; iz++)
                    for (int ix = 0; ix < offsets.Length; ix++)
                    {
                        float tx = offsets[ix];
                        float tz = offsets[iz];
                        float sampleX = key.X + size * tx;
                        float sampleZ = key.Z + size * tz;
                        int x = (int)MathF.Round(sampleX);
                        int z = (int)MathF.Round(sampleZ);

                        float actual;
                        ushort material;
                        ushort flags;
                        if (hasStoredData)
                        {
                            actual = source.GetDensity(x, y, z);
                            material = actual > 0f
                                ? source.GetMaterialId(x, y, z, knownSolid: true)
                                : (ushort)0;
                            flags = actual > 0f ? source.GetFlags(x, y, z) : (ushort)0;
                        }
                        else if (sampleX < 0f || sampleX > source.WidthSamples - 1 ||
                                 sampleY < 0f || sampleY > source.HeightSamples - 1 ||
                                 sampleZ < 0f || sampleZ > source.DepthSamples - 1)
                        {
                            actual = sampleY < 0f ? 8f : -1f;
                            material = 0;
                            flags = 0;
                        }
                        else
                        {
                            Vector3 worldPosition = source.OriginMeters +
                                new Vector3(sampleX, sampleY, sampleZ) * spacing;
                            actual = TerrainDensitySource.GetDensity(
                                worldPosition, source.OriginMeters,
                                source.WidthMeters, source.DepthMeters);
                            material = actual > 0f
                                ? TerrainDensitySource.GetMaterialId(
                                    worldPosition, source.OriginMeters,
                                    source.WidthMeters, source.DepthMeters)
                                : (ushort)0;
                            flags = 0;
                        }

                        float interpolated = corners.Evaluate(tx, ty, tz);
                        maxDensityResidual = Math.Max(
                            maxDensityResidual, MathF.Abs(actual - interpolated));
                        minDensity = Math.Min(minDensity, actual);
                        maxDensity = Math.Max(maxDensity, actual);
                        float surfaceError = corners.SurfaceError(
                            actual, interpolated, tx, ty, tz, size * spacing);
                        maxSurfaceError = Math.Max(maxSurfaceError, surfaceError);

                        if ((actual > 0f) != (interpolated > 0f))
                            signMismatch = true;

                        if (actual <= 0f)
                            continue;

                        if (hasSolidMetadata &&
                            (material != firstMaterial || flags != firstFlags))
                            hasMaterialBoundary = true;
                        else if (!hasSolidMetadata)
                        {
                            firstMaterial = material;
                            firstFlags = flags;
                            hasSolidMetadata = true;
                        }
                    }
                }
            }
        }

        Span<ushort> cornerMaterials = stackalloc ushort[8];
        Span<ushort> cornerFlags = stackalloc ushort[8];
        Span<float> cornerDensity = stackalloc float[8]
        {
            d000, d100, d110, d010, d001, d101, d111, d011
        };
        Span<int> cornerX = stackalloc int[8]
        {
            key.X, key.X + size, key.X + size, key.X,
            key.X, key.X + size, key.X + size, key.X
        };
        Span<int> cornerY = stackalloc int[8]
        {
            key.Y, key.Y, key.Y + size, key.Y + size,
            key.Y, key.Y, key.Y + size, key.Y + size
        };
        Span<int> cornerZ = stackalloc int[8]
        {
            key.Z, key.Z, key.Z, key.Z,
            key.Z + size, key.Z + size, key.Z + size, key.Z + size
        };

        for (int i = 0; i < 8; i++)
        {
            if (cornerDensity[i] <= 0f)
                continue;

            cornerMaterials[i] = source.GetMaterialId(
                cornerX[i], cornerY[i], cornerZ[i], knownSolid: true);
            cornerFlags[i] = source.GetFlags(
                cornerX[i], cornerY[i], cornerZ[i]);
        }

        ushort referenceMaterial = 0;
        ushort referenceFlags = 0;
        bool hasReference = false;
        for (int i = 0; i < 8; i++)
        {
            if (cornerDensity[i] <= 0f)
                continue;

            if (hasReference &&
                (cornerMaterials[i] != referenceMaterial ||
                 cornerFlags[i] != referenceFlags))
                hasMaterialBoundary = true;
            else if (!hasReference)
            {
                referenceMaterial = cornerMaterials[i];
                referenceFlags = cornerFlags[i];
                hasReference = true;
            }
        }

        bool hasMixedSigns = minDensity <= 0f && maxDensity > 0f;
        float nearestSurfaceDistance = hasMixedSigns
            ? 0f
            : minDensity > 0f
                ? minDensity
                : -maxDensity;

        return new TerrainAdaptiveSampleAnalysis(
            corners,
            maxSurfaceError,
            maxDensityResidual,
            signMismatch,
            hasMaterialBoundary,
            minDensity,
            maxDensity,
            hasMixedSigns,
            nearestSurfaceDistance);
    }

    private static bool TouchesTileBoundary(
        in TerrainSourceNodeKey key,
        in TerrainSampleBounds core,
        int band)
    {
        int size = key.IntervalSize;
        int maxX = key.X + size;
        int maxY = key.Y + size;
        int maxZ = key.Z + size;

        return Overlaps(key.X, maxX, core.MinX - band, core.MinX + band) ||
               Overlaps(key.X, maxX, core.MaxX - band, core.MaxX + band) ||
               Overlaps(key.Y, maxY, core.MinY - band, core.MinY + band) ||
               Overlaps(key.Y, maxY, core.MaxY - band, core.MaxY + band) ||
               Overlaps(key.Z, maxZ, core.MinZ - band, core.MinZ + band) ||
               Overlaps(key.Z, maxZ, core.MaxZ - band, core.MaxZ + band);
    }

    private static bool Overlaps(int aMin, int aMax, int bMin, int bMax) =>
        aMax >= bMin && aMin <= bMax;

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
        ITerrainDensityView source,
        in TerrainSampleBounds requested)
    {
        if (requested.IsEmpty ||
            requested.MaxX < 0 || requested.MaxY < 0 || requested.MaxZ < 0 ||
            requested.MinX >= source.WidthSamples ||
            requested.MinY >= source.HeightSamples ||
            requested.MinZ >= source.DepthSamples)
            return TerrainSampleBounds.Empty;

        return new TerrainSampleBounds(
            Math.Clamp(requested.MinX, 0, source.WidthSamples - 1),
            Math.Clamp(requested.MinY, 0, source.HeightSamples - 1),
            Math.Clamp(requested.MinZ, 0, source.DepthSamples - 1),
            Math.Clamp(requested.MaxX, 0, source.WidthSamples - 1),
            Math.Clamp(requested.MaxY, 0, source.HeightSamples - 1),
            Math.Clamp(requested.MaxZ, 0, source.DepthSamples - 1));
    }

    private static TerrainSampleBounds GetWorldNodeBounds(
        ITerrainDensityView source,
        in TerrainSourceNodeKey key)
    {
        int size = key.IntervalSize;
        return new TerrainSampleBounds(
            key.X, key.Y, key.Z,
            (int)Math.Min((long)key.X + size, source.WidthSamples - 1),
            (int)Math.Min((long)key.Y + size, source.HeightSamples - 1),
            (int)Math.Min((long)key.Z + size, source.DepthSamples - 1));
    }

    private static bool TryGetNodeBounds(
        ITerrainDensityView source,
        in TerrainSampleBounds query,
        in TerrainSourceNodeKey key,
        out TerrainSampleBounds bounds)
    {
        int size = key.IntervalSize;
        int minX = Math.Max(key.X, query.MinX);
        int minY = Math.Max(key.Y, query.MinY);
        int minZ = Math.Max(key.Z, query.MinZ);
        int maxX = (int)Math.Min((long)key.X + size, Math.Min(query.MaxX, source.WidthSamples - 1));
        int maxY = (int)Math.Min((long)key.Y + size, Math.Min(query.MaxY, source.HeightSamples - 1));
        int maxZ = (int)Math.Min((long)key.Z + size, Math.Min(query.MaxZ, source.DepthSamples - 1));

        if (maxX <= minX || maxY <= minY || maxZ <= minZ)
        {
            bounds = TerrainSampleBounds.Empty;
            return false;
        }

        bounds = new TerrainSampleBounds(minX, minY, minZ, maxX, maxY, maxZ);
        return true;
    }

    private static int CountIntersectingChildren(
        ITerrainDensityView source,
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

            if (TryGetNodeBounds(source, query, child, out _))
                count++;
        }

        return count;
    }

    private static void PushIntersectingChildren(
        ITerrainDensityView source,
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

            if (TryGetNodeBounds(source, query, child, out _))
                pending.Push(child);
        }
    }

}
