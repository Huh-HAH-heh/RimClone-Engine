using System.Numerics;

using RimClone.Engine.Diagnostics;

namespace RimClone.Engine.Terrain;

/// <summary>
/// Full-world, camera-driven 3D LOD selection. No draw-distance cutoff is used:
/// every root intersecting the finite world is covered by one or more selected leaves.
/// Adjacent leaves are balanced to 2:1 before transition masks are generated.
///
/// The selector is stateful and intentionally single-caller. It reuses all working
/// collections and keeps previous split decisions to provide a 1.2/0.7 px hysteresis.
/// A feature constraint can cap the coarsest permitted LOD for a source-space AABB.
/// </summary>
internal sealed class TerrainLodSelector
{
    private readonly int _chunkCells;
    private int _maxLod;
    private bool _bootstrapCheckpointWritten;
    private bool _selectCheckpointWritten;
    private readonly HashSet<TerrainLodNodeKey> _leaves = new();
    private readonly HashSet<TerrainLodNodeKey> _previousSplitNodes = new();
    private readonly Queue<TerrainLodNodeKey> _balanceQueue = new();
    private readonly List<TerrainLodNodeKey> _cameraCandidates = new(262_144);
    private readonly List<TerrainLodDrawCommand> _commands = new();
    private readonly List<TerrainLodPrioritizedCommand> _prioritizedCommands = new();
    // The 4,608 m world has 324 root nodes at the default 32 * 8 m root
    // size. A fully expanded 3-level octree contains at most 189,540 nodes.
    // Retain that complete working set; clearing at 65k caused repeated 27-probe
    // SDF evaluations whenever the camera triggered another selection.
    private readonly Dictionary<TerrainLodNodeKey, float> _fieldErrorCache = new(262_144);
    private readonly HashSet<TerrainLodNodeKey> _topologyMismatchCache = new();
    private readonly Dictionary<TerrainLodNodeKey, int> _featureLodCache = new(262_144);
    private readonly HashSet<TerrainLodNodeKey> _uniformEvaluatedNodes = new();
    private readonly HashSet<TerrainLodNodeKey> _surfaceFreeNodes = new();
    private readonly HashSet<TerrainLodNodeKey> _approximateSurfaceFreeNodes = new();
    private bool _surfaceFreeSetDirty = true;
    private readonly List<TerrainLodNodeKey> _localBalanceSeeds = new(256);
    private long _fieldErrorSourceVersion = -1;
    private int _rootCount;
    private bool _hasSelection;

    internal int LastVisitedRootCount { get; private set; }

    private TerrainLodSelectionSnapshot _world = null!;
    private TerrainLodCamera _camera;
    private Func<TerrainSampleBounds, int>? _maximumAllowedLod;
    private float _inverseProjectionScale;
    private int _balancedSplits;
    private double _maximumProjectedError;
    private float _maximumPixelDrivenWorldError;
    private int _evaluatedNodes;
    private int _featureSplitNodes;
    private int _projectionSplitNodes;
    private int _topologySplitNodes;
    private int _cameraCandidateNodes;
    private TerrainLodSelectionResult _lastResult;
    private bool _hasResult;
    private bool _hasCameraErrorBaseline;

    public int MaximumLod => _maxLod;

    public void SetMaximumLod(int maximumLod)
    {
        if (maximumLod is < 0 or > 3)
            throw new ArgumentOutOfRangeException(nameof(maximumLod));
        if (_maxLod == maximumLod)
            return;

        _maxLod = maximumLod;
        _previousSplitNodes.Clear();
        _fieldErrorCache.Clear();
        _topologyMismatchCache.Clear();
        _featureLodCache.Clear();
        _uniformEvaluatedNodes.Clear();
        _surfaceFreeNodes.Clear();
        _approximateSurfaceFreeNodes.Clear();
        _surfaceFreeSetDirty = true;
        _maximumPixelDrivenWorldError = 0f;
        _hasSelection = false;
        _hasResult = false;
        _hasCameraErrorBaseline = false;
    }

    public TerrainLodSelector(int chunkCells = 32, int maxLod = 3)
    {
        if (chunkCells is < 4 or > 32 || (chunkCells & (chunkCells - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(chunkCells), "Chunk cells must be a power of two from 4 through 32.");
        if (maxLod is < 0 or > 3)
            throw new ArgumentOutOfRangeException(nameof(maxLod), "This prototype supports 1/2/4/8 m surface steps.");

        _chunkCells = chunkCells;
        _maxLod = maxLod;
    }

    public TerrainLodSelectionResult Select(
        TerrainWorldData world,
        in TerrainLodCamera camera,
        Func<TerrainSampleBounds, int>? maximumAllowedLod = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        return Select(world.CaptureLodSelectionSnapshot(), camera, maximumAllowedLod);
    }

    public TerrainLodSelectionResult Select(
        TerrainLodSelectionSnapshot world,
        in TerrainLodCamera camera,
        Func<TerrainSampleBounds, int>? maximumAllowedLod = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        ValidateCamera(camera);

        bool checkpointSelection = !_selectCheckpointWritten;
        if (checkpointSelection)
            TerrainDiagnostics.Checkpoint($"LOD_SELECTOR_SELECT_BEGIN version={world.Version}");

        _world = world;
        if (_fieldErrorSourceVersion != world.Version)
        {
            _fieldErrorCache.Clear();
            _topologyMismatchCache.Clear();
            _featureLodCache.Clear();
            _uniformEvaluatedNodes.Clear();
            _surfaceFreeNodes.Clear();
        _approximateSurfaceFreeNodes.Clear();
            _surfaceFreeSetDirty = true;
            _maximumPixelDrivenWorldError = 0f;
            _fieldErrorSourceVersion = world.Version;
        }

        ConfigureCamera(camera, maximumAllowedLod);
        ResetSelectionCounters();
        _balancedSplits = 0;
        _maximumProjectedError = 0d;
        _leaves.Clear();
        _commands.Clear();
        _balanceQueue.Clear();
        _localBalanceSeeds.Clear();
        _cameraCandidates.Clear();

        int rootSize = checked(_chunkCells << _maxLod);
        int rootMaxX = (world.WidthCells - 1) / rootSize;
        int rootMaxY = (world.HeightCells - 1) / rootSize;
        int rootMaxZ = (world.DepthCells - 1) / rootSize;
        _rootCount = 0;

        for (int z = 0; z <= rootMaxZ; z++)
        for (int y = 0; y <= rootMaxY; y++)
        for (int x = 0; x <= rootMaxX; x++)
        {
            Visit(new TerrainLodNodeKey(_maxLod, x, y, z));
            _rootCount++;
        }

        LastVisitedRootCount = _rootCount;
        Balance();
        ClassifyUnvisitedLeaves();
        TerrainLodSelectionResult selection = CompleteSelection();
        _hasCameraErrorBaseline = true;
        if (checkpointSelection)
        {
            TerrainDiagnostics.Checkpoint(
                $"LOD_SELECTOR_SELECT_END version={world.Version} roots={_rootCount} " +
                $"leaves={_leaves.Count} commands={_commands.Count}");
            _selectCheckpointWritten = true;
        }
        return selection;
    }

    /// <summary>
    /// Fast initial full-world cover. It deliberately emits only maximum-LOD roots;
    /// the camera-driven selector replaces this temporary cover after it is visible.
    /// Source data is unchanged; this temporary cover is replaced by detailed meshes.
    /// </summary>
    public TerrainLodSelectionResult SelectCoarseBootstrap(
        TerrainLodSelectionSnapshot world,
        in TerrainLodCamera camera)
    {
        ArgumentNullException.ThrowIfNull(world);
        ValidateCamera(camera);

        bool checkpointBootstrap = !_bootstrapCheckpointWritten;
        if (checkpointBootstrap)
            TerrainDiagnostics.Checkpoint($"LOD_SELECTOR_BOOTSTRAP_BEGIN version={world.Version}");

        _world = world;
        if (_fieldErrorSourceVersion != world.Version)
        {
            _fieldErrorCache.Clear();
            _topologyMismatchCache.Clear();
            _featureLodCache.Clear();
            _uniformEvaluatedNodes.Clear();
            _surfaceFreeNodes.Clear();
        _approximateSurfaceFreeNodes.Clear();
            _surfaceFreeSetDirty = true;
            _maximumPixelDrivenWorldError = 0f;
            _fieldErrorSourceVersion = world.Version;
        }

        _uniformEvaluatedNodes.Clear();
        _surfaceFreeNodes.Clear();
        _approximateSurfaceFreeNodes.Clear();
        _surfaceFreeSetDirty = true;
        ConfigureCamera(camera, null);
        ResetSelectionCounters();
        _balancedSplits = 0;
        _maximumProjectedError = 0d;
        _maximumPixelDrivenWorldError = 0f;
        _previousSplitNodes.Clear();
        _leaves.Clear();
        _commands.Clear();
        _balanceQueue.Clear();
        _localBalanceSeeds.Clear();
        _cameraCandidates.Clear();

        int rootSize = checked(_chunkCells << _maxLod);
        int rootMaxX = (world.WidthCells - 1) / rootSize;
        int rootMaxY = (world.HeightCells - 1) / rootSize;
        int rootMaxZ = (world.DepthCells - 1) / rootSize;
        _rootCount = 0;

        for (int z = 0; z <= rootMaxZ; z++)
        for (int y = 0; y <= rootMaxY; y++)
        for (int x = 0; x <= rootMaxX; x++)
        {
            TerrainLodNodeKey root = new(_maxLod, x, y, z);
            if (IntersectsWorld(root.Bounds(_chunkCells)))
                _leaves.Add(root);
            _rootCount++;
        }

        LastVisitedRootCount = _rootCount;
        TerrainLodSelectionResult selection = CompleteSelection();
        _hasCameraErrorBaseline = false;
        if (checkpointBootstrap)
        {
            TerrainDiagnostics.Checkpoint(
                $"LOD_SELECTOR_BOOTSTRAP_END version={world.Version} roots={_rootCount} " +
                $"leaves={_leaves.Count} commands={_commands.Count}");
            _bootstrapCheckpointWritten = true;
        }
        return selection;
    }

    /// <summary>
    /// Applies camera movement to the retained octree without revisiting the world.
    /// Only previously split nodes and current leaves whose AABBs enter the
    /// conservative projected-error influence radius are reconsidered.
    /// </summary>
    public TerrainLodSelectionResult SelectCameraIncremental(
        TerrainLodSelectionSnapshot world,
        in TerrainLodCamera camera,
        Func<TerrainSampleBounds, int>? maximumAllowedLod = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        ValidateCamera(camera);

        if (!_hasSelection || !_hasResult || !_hasCameraErrorBaseline ||
            world.Version != _fieldErrorSourceVersion ||
            camera.ViewportHeight != _camera.ViewportHeight ||
            MathF.Abs(camera.VerticalFovRadians - _camera.VerticalFovRadians) > 1e-4f ||
            MathF.Abs(camera.TargetErrorPixels - _camera.TargetErrorPixels) > 1e-4f)
            return Select(world, camera, maximumAllowedLod);

        TerrainLodCamera previousCamera = _camera;
        _world = world;
        ConfigureCamera(camera, maximumAllowedLod);
        ResetSelectionCounters();
        _balancedSplits = 0;
        _maximumProjectedError = _lastResult.Statistics.MaximumProjectedErrorPixels;
        _localBalanceSeeds.Clear();
        _cameraCandidates.Clear();

        if (_maximumPixelDrivenWorldError <= 0f)
            return CompleteSelection(rebuildCommands: false);

        // A node can cross either hysteresis threshold only inside this radius.
        // Visiting root branches spatially avoids scanning every leaf in the world.
        float influenceRadius = _maximumPixelDrivenWorldError *
            _inverseProjectionScale / (camera.TargetErrorPixels * 0.70f);
        float influenceRadiusSquared = influenceRadius * influenceRadius;

        int rootSize = checked(_chunkCells << _maxLod);
        int rootMaxX = (_world.WidthCells - 1) / rootSize;
        int rootMaxY = (_world.HeightCells - 1) / rootSize;
        int rootMaxZ = (_world.DepthCells - 1) / rootSize;
        LastVisitedRootCount = 0;

        for (int z = 0; z <= rootMaxZ; z++)
        for (int y = 0; y <= rootMaxY; y++)
        for (int x = 0; x <= rootMaxX; x++)
        {
            TerrainLodNodeKey root = new(_maxLod, x, y, z);
            if (!IntersectsWorld(root.Bounds(_chunkCells)) ||
                !IsWithinCameraInfluence(
                    root, previousCamera.Position, camera.Position,
                    influenceRadiusSquared))
                continue;

            LastVisitedRootCount++;
            CollectCameraCandidates(
                root,
                previousCamera.Position,
                camera.Position,
                influenceRadiusSquared);
        }

        // Process parent nodes first. If one merges, descendants are skipped.
        _cameraCandidates.Sort(static (a, b) => b.Lod.CompareTo(a.Lod));
        bool topologyChanged = false;

        foreach (TerrainLodNodeKey node in _cameraCandidates)
        {
            if (HasLeafAncestor(node))
                continue;

            bool isLeaf = _leaves.Contains(node);
            bool shouldSplit = ShouldSplit(node);
            if (isLeaf)
            {
                if (!shouldSplit)
                    continue;

                _leaves.Remove(node);
                for (int child = 0; child < 8; child++)
                    Visit(node.Child(child), collectLocalSeeds: true);

                topologyChanged = true;
                continue;
            }

            if (shouldSplit)
                continue;

            RemoveDescendantLeaves(node);
            if (_leaves.Add(node))
            {
                _localBalanceSeeds.Add(node);
                topologyChanged = true;
            }
        }

        if (topologyChanged)
        {
            BalanceLocal();
            ClassifyUnvisitedLeaves();
        }

        return CompleteSelection(rebuildCommands: topologyChanged);
    }

    private void CollectCameraCandidates(
        in TerrainLodNodeKey root,
        Vector3 previousPosition,
        Vector3 currentPosition,
        float radiusSquared)
    {
        Span<TerrainLodNodeKey> pending = stackalloc TerrainLodNodeKey[1 + 7 * _maxLod];
        int pendingCount = 0;
        pending[pendingCount++] = root;

        while (pendingCount > 0)
        {
            TerrainLodNodeKey node = pending[--pendingCount];
            if (!IntersectsWorld(node.Bounds(_chunkCells)) ||
                !IsWithinCameraInfluence(
                    node, previousPosition, currentPosition, radiusSquared))
                continue;

            bool isLeaf = _leaves.Contains(node);
            bool isSplit = _previousSplitNodes.Contains(node);
            if (!isLeaf && !isSplit)
                continue;

            if (node.Lod > 0 && !IsFeatureForced(node))
            {
                _cameraCandidates.Add(node);
                _cameraCandidateNodes++;
            }

            if (!isSplit)
                continue;

            for (int child = 7; child >= 0; child--)
                pending[pendingCount++] = node.Child(child);
        }
    }

    private bool IsFeatureForced(in TerrainLodNodeKey node) =>
        node.Lod > GetAllowedLod(node);

    private int GetAllowedLod(in TerrainLodNodeKey node)
    {
        if (!_featureLodCache.TryGetValue(node, out int allowedLod))
        {
            TerrainSampleBounds bounds = node.Bounds(_chunkCells);
            allowedLod = _world.GetMaximumAllowedLod(node, _chunkCells, _maxLod);
            if (_maximumAllowedLod is not null)
                allowedLod = Math.Min(allowedLod, _maximumAllowedLod(bounds));

            _featureLodCache.Add(node, allowedLod);
        }

        return Math.Clamp(allowedLod, 0, _maxLod);
    }

    private bool IsWithinCameraInfluence(
        in TerrainLodNodeKey node,
        Vector3 previousPosition,
        Vector3 currentPosition,
        float radiusSquared)
    {
        int size = node.SizeCells(_chunkCells);
        Vector3 min = _world.OriginMeters + new Vector3(
            node.X * size, node.Y * size, node.Z * size) *
            TerrainGrid.SampleSpacingMeters;
        Vector3 max = min + new Vector3(size) * TerrainGrid.SampleSpacingMeters;

        Vector3 previousClosest = Vector3.Clamp(previousPosition, min, max);
        if (Vector3.DistanceSquared(previousPosition, previousClosest) <= radiusSquared)
            return true;

        Vector3 currentClosest = Vector3.Clamp(currentPosition, min, max);
        return Vector3.DistanceSquared(currentPosition, currentClosest) <= radiusSquared;
    }

    private bool HasLeafAncestor(in TerrainLodNodeKey node)
    {
        TerrainLodNodeKey ancestor = node.Parent;
        while (ancestor.Lod <= _maxLod)
        {
            if (_leaves.Contains(ancestor))
                return true;
            if (ancestor.Lod == _maxLod)
                break;
            ancestor = ancestor.Parent;
        }

        return false;
    }

    private void ResetSelectionCounters()
    {
        _evaluatedNodes = 0;
        _featureSplitNodes = 0;
        _projectionSplitNodes = 0;
        _topologySplitNodes = 0;
        _cameraCandidateNodes = 0;
    }

    /// <summary>
    /// Re-evaluates only the octree subtrees influenced by an edited source region.
    /// The existing leaf set is retained outside a conservative one-root halo.
    /// Face neighbours are included in local balancing so 2:1 Transvoxel seams
    /// remain valid when an edit introduces finer leaves beside old coarse leaves.
    /// </summary>
    public TerrainLodSelectionResult SelectLocal(
        TerrainLodSelectionSnapshot world,
        in TerrainLodCamera camera,
        in TerrainSampleBounds changedBounds,
        Func<TerrainSampleBounds, int>? maximumAllowedLod = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (!_hasSelection || changedBounds.IsEmpty)
            return Select(world, camera, maximumAllowedLod);

        ValidateCamera(camera);
        _world = world;
        _fieldErrorSourceVersion = world.Version;
        ConfigureCamera(camera, maximumAllowedLod);

        ResetSelectionCounters();
        _balancedSplits = 0;
        _balanceQueue.Clear();
        _localBalanceSeeds.Clear();
        _cameraCandidates.Clear();

        InvalidateLocalCaches(changedBounds);

        int rootSize = checked(_chunkCells << _maxLod);
        int rootInfluenceSize = 1 << Math.Max(
            4, BitOperations.Log2((uint)_chunkCells) + _maxLod);
        TerrainSampleBounds selectionBounds =
            ExpandLocalBounds(changedBounds, rootInfluenceSize);
        int rootMaxX = (world.WidthCells - 1) / rootSize;
        int rootMaxY = (world.HeightCells - 1) / rootSize;
        int rootMaxZ = (world.DepthCells - 1) / rootSize;

        int minRootX = Math.Clamp(selectionBounds.MinX / rootSize, 0, rootMaxX);
        int minRootY = Math.Clamp(selectionBounds.MinY / rootSize, 0, rootMaxY);
        int minRootZ = Math.Clamp(selectionBounds.MinZ / rootSize, 0, rootMaxZ);
        int maxRootX = Math.Clamp(selectionBounds.MaxX / rootSize, 0, rootMaxX);
        int maxRootY = Math.Clamp(selectionBounds.MaxY / rootSize, 0, rootMaxY);
        int maxRootZ = Math.Clamp(selectionBounds.MaxZ / rootSize, 0, rootMaxZ);

        LastVisitedRootCount =
            (maxRootX - minRootX + 1) *
            (maxRootY - minRootY + 1) *
            (maxRootZ - minRootZ + 1);

        bool topologyChanged = false;
        for (int z = minRootZ; z <= maxRootZ; z++)
        for (int y = minRootY; y <= maxRootY; y++)
        for (int x = minRootX; x <= maxRootX; x++)
            topologyChanged |= ReselectAffected(
                new TerrainLodNodeKey(_maxLod, x, y, z), changedBounds);

        BalanceLocal();
        topologyChanged |= _balancedSplits > 0;
        ClassifyUnvisitedLeaves();
        return CompleteSelection(rebuildCommands: topologyChanged);
    }

    private void ConfigureCamera(
        in TerrainLodCamera camera,
        Func<TerrainSampleBounds, int>? maximumAllowedLod)
    {
        _camera = camera;
        _maximumAllowedLod = maximumAllowedLod;
        _inverseProjectionScale =
            camera.ViewportHeight /
            (2f * MathF.Tan(camera.VerticalFovRadians * 0.5f));
    }

    private TerrainLodSelectionResult CompleteSelection(bool rebuildCommands = true)
    {
        if (!rebuildCommands && _hasResult)
        {
            TerrainLodSelectionStatistics previous = _lastResult.Statistics;
            HashSet<TerrainLodNodeKey>? surfaceFreeNodes = _lastResult.SurfaceFreeNodes;
            if (_surfaceFreeSetDirty)
            {
                surfaceFreeNodes = BuildSurfaceFreeLeafSet();
                _surfaceFreeSetDirty = false;
            }

            _lastResult = _lastResult with
            {
                Statistics = previous with
                {
                    BalancedSplits = _balancedSplits,
                    EvaluatedNodes = _evaluatedNodes,
                    FeatureSplitNodes = _featureSplitNodes,
                    ProjectionSplitNodes = _projectionSplitNodes,
                    CameraCandidateNodes = _cameraCandidateNodes,
                    TopologySplitNodes = _topologySplitNodes
                },
                SurfaceFreeNodes = surfaceFreeNodes
            };
            _hasSelection = true;
            return _lastResult;
        }

        if (rebuildCommands)
        {
            _surfaceFreeSetDirty = true;
            BuildCommands();
            BuildPreviousSplitSet();
        }

        int lod0 = 0, lod1 = 0, lod2 = 0, lod3 = 0;
        foreach (TerrainLodNodeKey node in _leaves)
        {
            switch (node.Lod)
            {
                case 0: lod0++; break;
                case 1: lod1++; break;
                case 2: lod2++; break;
                case 3: lod3++; break;
            }
        }

        var statistics = new TerrainLodSelectionStatistics(
            _rootCount,
            _leaves.Count,
            _balancedSplits,
            lod0,
            lod1,
            lod2,
            lod3,
            _maximumProjectedError)
        {
            EvaluatedNodes = _evaluatedNodes,
            FeatureSplitNodes = _featureSplitNodes,
            ProjectionSplitNodes = _projectionSplitNodes,
            TopologySplitNodes = _topologySplitNodes,
            CameraCandidateNodes = _cameraCandidateNodes
        };

        _hasSelection = true;
        HashSet<TerrainLodNodeKey>? currentSurfaceFreeNodes = BuildSurfaceFreeLeafSet();
        _surfaceFreeSetDirty = false;
        _lastResult = new TerrainLodSelectionResult(
            _commands.ToArray(),
            statistics,
            ComputeSelectionSignature(_commands),
            new HashSet<TerrainLodDrawCommand>(_commands),
            BuildNodeLookup(_commands))
        {
            SurfaceFreeNodes = currentSurfaceFreeNodes
        };
        _hasResult = true;
        return _lastResult;
    }

    private void ClassifyUnvisitedLeaves()
    {
        foreach (TerrainLodNodeKey node in _leaves)
        {
            bool validateAtCurrentDistance = RequiresSurfaceValidation(node);
            if (_approximateSurfaceFreeNodes.Contains(node) && validateAtCurrentDistance)
            {
                _approximateSurfaceFreeNodes.Remove(node);
                _surfaceFreeNodes.Remove(node);
                _uniformEvaluatedNodes.Remove(node);
                _surfaceFreeSetDirty = true;
            }
            else if (_surfaceFreeNodes.Contains(node) || validateAtCurrentDistance)
            {
                continue;
            }

            if (!_uniformEvaluatedNodes.Add(node))
                continue;

            int size = node.SizeCells(_chunkCells);
            var sourceKey = new TerrainSourceNodeKey(
                checked(node.X * size),
                checked(node.Y * size),
                checked(node.Z * size),
                (byte)BitOperations.Log2((uint)size));

            if (TerrainSourceHierarchy.TryClassifyUniformForLod(
                    _world, sourceKey, out _, out bool conservativeProof))
            {
                _surfaceFreeNodes.Add(node);
                if (!conservativeProof)
                    _approximateSurfaceFreeNodes.Add(node);
                _surfaceFreeSetDirty = true;
            }
        }
    }

    private bool RequiresSurfaceValidation(in TerrainLodNodeKey node)
    {
        int size = node.SizeCells(_chunkCells);
        float worldSize = size * TerrainGrid.SampleSpacingMeters;
        Vector3 min = _world.OriginMeters + new Vector3(
            node.X * size,
            node.Y * size,
            node.Z * size) * TerrainGrid.SampleSpacingMeters;
        Vector3 max = min + new Vector3(worldSize);
        Vector3 closest = Vector3.Clamp(_camera.Position, min, max);
        float depth = MathF.Max(0.1f, Vector3.Distance(_camera.Position, closest));
        float projectedDiameter = worldSize * _inverseProjectionScale / depth;
        float validationThreshold = MathF.Max(8f, _camera.TargetErrorPixels * 3f);
        return projectedDiameter >= validationThreshold;
    }

    private HashSet<TerrainLodNodeKey>? BuildSurfaceFreeLeafSet()
    {
        HashSet<TerrainLodNodeKey>? result = null;
        foreach (TerrainLodNodeKey node in _leaves)
        {
            if (!_surfaceFreeNodes.Contains(node))
                continue;

            (result ??= new HashSet<TerrainLodNodeKey>()).Add(node);
        }

        return result;
    }

    private TerrainSampleBounds ExpandLocalBounds(
        in TerrainSampleBounds bounds,
        int expansion)
    {
        static int Clamp(long value, int maximum) =>
            (int)Math.Clamp(value, 0L, maximum);

        return new TerrainSampleBounds(
            Clamp((long)bounds.MinX - expansion, _world.WidthCells),
            Clamp((long)bounds.MinY - expansion, _world.HeightCells),
            Clamp((long)bounds.MinZ - expansion, _world.DepthCells),
            Clamp((long)bounds.MaxX + expansion, _world.WidthCells),
            Clamp((long)bounds.MaxY + expansion, _world.HeightCells),
            Clamp((long)bounds.MaxZ + expansion, _world.DepthCells));
    }

    private void InvalidateLocalCaches(in TerrainSampleBounds bounds)
    {
        for (int lod = 0; lod <= _maxLod; lod++)
        {
            int size = checked(_chunkCells << lod);
            int influenceSize = 1 << Math.Max(
                4, BitOperations.Log2((uint)_chunkCells) + lod);
            int maxX = (int)Math.Min((long)(_world.WidthCells - 1) / size,
                ((long)bounds.MaxX + influenceSize) / size);
            int maxY = (int)Math.Min((long)(_world.HeightCells - 1) / size,
                ((long)bounds.MaxY + influenceSize) / size);
            int maxZ = (int)Math.Min((long)(_world.DepthCells - 1) / size,
                ((long)bounds.MaxZ + influenceSize) / size);
            int minX = Math.Max(0, (int)(((long)bounds.MinX - influenceSize) / size));
            int minY = Math.Max(0, (int)(((long)bounds.MinY - influenceSize) / size));
            int minZ = Math.Max(0, (int)(((long)bounds.MinZ - influenceSize) / size));

            for (int z = minZ; z <= maxZ; z++)
            for (int y = minY; y <= maxY; y++)
            for (int x = minX; x <= maxX; x++)
            {
                var node = new TerrainLodNodeKey(lod, x, y, z);
                _fieldErrorCache.Remove(node);
                _topologyMismatchCache.Remove(node);
                _featureLodCache.Remove(node);
                bool removedUniformState =
                    _uniformEvaluatedNodes.Remove(node) |
                    _surfaceFreeNodes.Remove(node) |
                    _approximateSurfaceFreeNodes.Remove(node);
                _surfaceFreeSetDirty |= removedUniformState;
            }
        }
    }

    private bool ReselectAffected(
        in TerrainLodNodeKey node,
        in TerrainSampleBounds changedBounds)
    {
        TerrainSampleBounds bounds = node.Bounds(_chunkCells);
        int influenceSize = 1 << Math.Max(
            4, BitOperations.Log2((uint)_chunkCells) + node.Lod);
        TerrainSampleBounds nodeInfluenceBounds =
            ExpandLocalBounds(changedBounds, influenceSize);
        if (!IntersectsWorld(bounds) || !Intersects(bounds, nodeInfluenceBounds))
            return false;

        bool wasLeaf = _leaves.Remove(node);
        bool shouldSplit = ShouldSplit(node);

        if (!shouldSplit)
        {
            if (wasLeaf)
            {
                _leaves.Add(node);
                _localBalanceSeeds.Add(node);
                return false;
            }

            bool changed = RemoveDescendantLeaves(node);
            changed |= _leaves.Add(node);
            _localBalanceSeeds.Add(node);
            return changed;
        }

        if (node.Lod == 0)
        {
            bool changed = _leaves.Add(node);
            _localBalanceSeeds.Add(node);
            return changed || wasLeaf;
        }

        if (wasLeaf)
        {
            for (int child = 0; child < 8; child++)
                Visit(node.Child(child), collectLocalSeeds: true);
            return true;
        }

        bool topologyChanged = false;
        for (int child = 0; child < 8; child++)
            topologyChanged |= ReselectAffected(node.Child(child), changedBounds);

        return topologyChanged;
    }

    private bool RemoveDescendantLeaves(in TerrainLodNodeKey node)
    {
        bool removed = _leaves.Remove(node);
        if (removed || node.Lod == 0)
            return removed;

        for (int child = 0; child < 8; child++)
            removed |= RemoveDescendantLeaves(node.Child(child));

        return removed;
    }

    private void BalanceLocal()
    {
        _balanceQueue.Clear();
        foreach (TerrainLodNodeKey seed in _localBalanceSeeds)
            EnqueueLeafAndFaceNeighbours(seed);

        while (_balanceQueue.TryDequeue(out TerrainLodNodeKey leaf))
        {
            if (!_leaves.Contains(leaf))
                continue;

            for (int faceIndex = 0; faceIndex < 6; faceIndex++)
            {
                TerrainCubeFace face = (TerrainCubeFace)faceIndex;
                TerrainLodNodeKey neighbour = leaf.Neighbour(face);

                for (int lod = leaf.Lod + 2; lod <= _maxLod; lod++)
                {
                    int shift = lod - leaf.Lod;
                    var ancestor = new TerrainLodNodeKey(
                        lod,
                        neighbour.X >> shift,
                        neighbour.Y >> shift,
                        neighbour.Z >> shift);

                    if (!_leaves.Remove(ancestor))
                        continue;
                    _balancedSplits++;
                    for (int child = 0; child < 8; child++)
                    {
                        TerrainLodNodeKey childNode = ancestor.Child(child);
                        if (!IntersectsWorld(childNode.Bounds(_chunkCells)))
                            continue;

                        _leaves.Add(childNode);
                        EnqueueLeafAndFaceNeighbours(childNode);
                    }

                    _balanceQueue.Enqueue(leaf);
                    break;
                }
            }
        }
    }

    private void EnqueueLeafAndFaceNeighbours(in TerrainLodNodeKey node)
    {
        if (!_leaves.Contains(node))
            return;

        _balanceQueue.Enqueue(node);

        int size = node.SizeCells(_chunkCells);
        int segments = 1 << node.Lod;
        int minX = node.X * size;
        int minY = node.Y * size;
        int minZ = node.Z * size;
        int mid = _chunkCells / 2;

        for (int faceIndex = 0; faceIndex < 6; faceIndex++)
        {
            TerrainCubeFace face = (TerrainCubeFace)faceIndex;
            for (int u = 0; u < segments; u++)
            for (int v = 0; v < segments; v++)
            {
                int offsetU = u * _chunkCells + mid;
                int offsetV = v * _chunkCells + mid;
                int x, y, z;

                switch (face)
                {
                    case TerrainCubeFace.NegativeX:
                        x = minX - 1; y = minY + offsetU; z = minZ + offsetV;
                        break;
                    case TerrainCubeFace.PositiveX:
                        x = minX + size; y = minY + offsetU; z = minZ + offsetV;
                        break;
                    case TerrainCubeFace.NegativeY:
                        x = minX + offsetU; y = minY - 1; z = minZ + offsetV;
                        break;
                    case TerrainCubeFace.PositiveY:
                        x = minX + offsetU; y = minY + size; z = minZ + offsetV;
                        break;
                    case TerrainCubeFace.NegativeZ:
                        x = minX + offsetU; y = minY + offsetV; z = minZ - 1;
                        break;
                    default:
                        x = minX + offsetU; y = minY + offsetV; z = minZ + size;
                        break;
                }

                if (TryFindLeafAtCell(x, y, z, out TerrainLodNodeKey adjacent))
                    _balanceQueue.Enqueue(adjacent);
            }
        }
    }

    private bool TryFindLeafAtCell(
        int x,
        int y,
        int z,
        out TerrainLodNodeKey leaf)
    {
        leaf = default;
        if (x < 0 || y < 0 || z < 0 ||
            x >= _world.WidthCells ||
            y >= _world.HeightCells ||
            z >= _world.DepthCells)
            return false;

        for (int lod = _maxLod; lod >= 0; lod--)
        {
            int size = _chunkCells << lod;
            var candidate = new TerrainLodNodeKey(
                lod, x / size, y / size, z / size);
            if (!_leaves.Contains(candidate))
                continue;

            leaf = candidate;
            return true;
        }

        return false;
    }

    private static Dictionary<TerrainLodNodeKey, TerrainLodDrawCommand> BuildNodeLookup(
        List<TerrainLodDrawCommand> commands)
    {
        var lookup = new Dictionary<TerrainLodNodeKey, TerrainLodDrawCommand>(commands.Count);
        foreach (TerrainLodDrawCommand command in commands)
            lookup.Add(command.Node, command);
        return lookup;
    }

    private static ulong ComputeSelectionSignature(
        List<TerrainLodDrawCommand> commands)
    {
        ulong xor = 0UL;
        ulong sum = 0UL;

        foreach (TerrainLodDrawCommand command in commands)
        {
            TerrainLodNodeKey node = command.Node;
            ulong hash = 14695981039346656037UL;
            Mix(ref hash, (uint)node.Lod);
            Mix(ref hash, unchecked((uint)node.X));
            Mix(ref hash, unchecked((uint)node.Y));
            Mix(ref hash, unchecked((uint)node.Z));
            Mix(ref hash, command.TransitionMask);

            xor ^= BitOperations.RotateLeft(hash, (int)(hash & 63UL));
            sum += hash * 0x9E3779B185EBCA87UL;
        }

        return xor ^ BitOperations.RotateLeft(sum, 23) ^ (ulong)commands.Count;

        static void Mix(ref ulong hash, uint value)
        {
            hash ^= value;
            hash *= 1099511628211UL;
        }
    }

    private bool ShouldSplit(in TerrainLodNodeKey node)
    {
        _evaluatedNodes++;
        if (!IntersectsWorld(node.Bounds(_chunkCells)))
            return false;

        bool validateAtCurrentDistance = RequiresSurfaceValidation(node);
        if (_surfaceFreeNodes.Contains(node))
        {
            if (!_approximateSurfaceFreeNodes.Contains(node) ||
                !validateAtCurrentDistance)
                return false;

            // A sample-based empty result is only a distant-field shortcut.
            // Once its projected footprint is visible, descend one level and
            // re-evaluate the children instead of keeping a possible hole.
            _surfaceFreeNodes.Remove(node);
            _approximateSurfaceFreeNodes.Remove(node);
            _uniformEvaluatedNodes.Remove(node);
            _surfaceFreeSetDirty = true;
            if (node.Lod > 0)
            {
                _featureSplitNodes++;
                return true;
            }
        }

        if (!validateAtCurrentDistance && _uniformEvaluatedNodes.Add(node))
        {
            int size = node.SizeCells(_chunkCells);
            var sourceKey = new TerrainSourceNodeKey(
                checked(node.X * size),
                checked(node.Y * size),
                checked(node.Z * size),
                (byte)BitOperations.Log2((uint)size));

            if (TerrainSourceHierarchy.TryClassifyUniformForLod(
                    _world, sourceKey, out _, out bool conservativeProof))
            {
                _surfaceFreeNodes.Add(node);
                if (!conservativeProof)
                    _approximateSurfaceFreeNodes.Add(node);
                _surfaceFreeSetDirty = true;
                return false;
            }
        }

        // Terminal 1 m nodes cannot split. They are still classified above so
        // proven solid/air nodes never enter the mesh capture and worker queues.
        if (node.Lod == 0)
            return false;

        int allowedLod = GetAllowedLod(node);
        if (node.Lod > allowedLod)
        {
            _featureSplitNodes++;
            return true;
        }

        float projectedError = EstimateProjectedError(node);
        _maximumProjectedError = Math.Max(_maximumProjectedError, projectedError);
        _maximumPixelDrivenWorldError = Math.Max(
            _maximumPixelDrivenWorldError,
            _fieldErrorCache[node]);

        bool mustSplitForTopology = _topologyMismatchCache.Contains(node);
        if (mustSplitForTopology)
            _topologySplitNodes++;

        bool wasPreviouslySplit = _previousSplitNodes.Contains(node);
        float threshold = _camera.TargetErrorPixels *
            (wasPreviouslySplit ? 0.70f : 1.20f);
        bool mustSplitForPixels = projectedError > threshold;
        if (mustSplitForPixels)
            _projectionSplitNodes++;

        return mustSplitForTopology || mustSplitForPixels;
    }

    private void Visit(
        in TerrainLodNodeKey root,
        bool collectLocalSeeds = false)
    {
        Span<TerrainLodNodeKey> pending = stackalloc TerrainLodNodeKey[1 + 7 * _maxLod];
        int pendingCount = 0;
        pending[pendingCount++] = root;

        while (pendingCount > 0)
        {
            TerrainLodNodeKey node = pending[--pendingCount];
            if (!IntersectsWorld(node.Bounds(_chunkCells)))
                continue;

            if (ShouldSplit(node))
            {
                // Reverse push preserves the original recursive child order (0..7).
                for (int child = 7; child >= 0; child--)
                    pending[pendingCount++] = node.Child(child);
                continue;
            }

            _leaves.Add(node);
            if (collectLocalSeeds)
                _localBalanceSeeds.Add(node);
        }
    }

    private float EstimateProjectedError(in TerrainLodNodeKey node)
    {
        int step = 1 << node.Lod;
        int size = _chunkCells * step;

        Vector3 min = _world.OriginMeters + new Vector3(
            node.X * size,
            node.Y * size,
            node.Z * size) * TerrainGrid.SampleSpacingMeters;

        Vector3 max = min + new Vector3(size, size, size) * TerrainGrid.SampleSpacingMeters;
        Vector3 closest = Vector3.Clamp(_camera.Position, min, max);
        float depth = MathF.Max(0.1f, Vector3.Distance(_camera.Position, closest));

        // Estimate source-field interpolation error so smooth regions can remain
        // coarse while curved terrain is refined. Authored/edited features are
        // protected independently by GetMaximumAllowedLod.
        float worldError = GetFieldInterpolationError(node);
        return worldError * _inverseProjectionScale / depth;
    }

    private float GetFieldInterpolationError(in TerrainLodNodeKey node)
    {
        if (_fieldErrorCache.TryGetValue(node, out float cached))
            return cached;

        int size = node.SizeCells(_chunkCells);
        int minX = node.X * size;
        int minY = node.Y * size;
        int minZ = node.Z * size;
        int maxX = minX + size;
        int maxY = minY + size;
        int maxZ = minZ + size;
        float spacing = TerrainGrid.SampleSpacingMeters;

        Span<float> corners = stackalloc float[8];
        for (int corner = 0; corner < 8; corner++)
        {
            int x = (corner & 1) == 0 ? minX : maxX;
            int y = (corner & 2) == 0 ? minY : maxY;
            int z = (corner & 4) == 0 ? minZ : maxZ;
            corners[corner] = _world.GetDensity(x, y, z);
        }

        var cornerData = new TerrainDensityCorners(
            TerrainWorldData.QuantizeDensity(corners[0]),
            TerrainWorldData.QuantizeDensity(corners[1]),
            TerrainWorldData.QuantizeDensity(corners[3]),
            TerrainWorldData.QuantizeDensity(corners[2]),
            TerrainWorldData.QuantizeDensity(corners[4]),
            TerrainWorldData.QuantizeDensity(corners[5]),
            TerrainWorldData.QuantizeDensity(corners[7]),
            TerrainWorldData.QuantizeDensity(corners[6]));

        var sourceKey = new TerrainSourceNodeKey(
            minX, minY, minZ,
            (byte)BitOperations.Log2((uint)size));
        bool hasStoredData = _world.IntersectsStoredBlocks(sourceKey);

        float maximumSurfaceError = 0f;
        bool topologyMismatch = false;
        for (int iz = 1; iz <= 3; iz++)
        for (int iy = 1; iy <= 3; iy++)
        for (int ix = 1; ix <= 3; ix++)
        {
            float tx = ix * 0.25f;
            float ty = iy * 0.25f;
            float tz = iz * 0.25f;
            float x = minX + size * tx;
            float y = minY + size * ty;
            float z = minZ + size * tz;

            float actual;
            if (hasStoredData)
            {
                actual = _world.GetDensity(
                    (int)MathF.Round(x),
                    (int)MathF.Round(y),
                    (int)MathF.Round(z));
            }
            else if (x < 0f || x > _world.WidthSamples - 1 ||
                     y < 0f || y > _world.HeightSamples - 1 ||
                     z < 0f || z > _world.DepthSamples - 1)
            {
                actual = y < 0f ? 8f : -1f;
            }
            else
            {
                Vector3 worldPosition = _world.OriginMeters +
                    new Vector3(x, y, z) * spacing;
                actual = TerrainDensitySource.GetDensity(
                    worldPosition,
                    _world.OriginMeters,
                    _world.WidthMeters,
                    _world.DepthMeters);
            }

            float interpolated = Trilinear(corners, tx, ty, tz);
            topologyMismatch |= (actual > 0f) != (interpolated > 0f);
            float surfaceError = cornerData.SurfaceError(
                actual, interpolated, tx, ty, tz, size * spacing);
            maximumSurfaceError = Math.Max(maximumSurfaceError, surfaceError);
        }

        if (topologyMismatch)
            _topologyMismatchCache.Add(node);

        _fieldErrorCache.Add(node, maximumSurfaceError);
        return maximumSurfaceError;
    }

    private static float Trilinear(
        ReadOnlySpan<float> d,
        float x,
        float y,
        float z)
    {
        float x00 = d[0] + (d[1] - d[0]) * x;
        float x10 = d[2] + (d[3] - d[2]) * x;
        float x01 = d[4] + (d[5] - d[4]) * x;
        float x11 = d[6] + (d[7] - d[6]) * x;
        float y0 = x00 + (x10 - x00) * y;
        float y1 = x01 + (x11 - x01) * y;
        return y0 + (y1 - y0) * z;
    }

    private static bool Intersects(
        in TerrainSampleBounds a,
        in TerrainSampleBounds b) =>
        a.MinX <= b.MaxX && a.MaxX >= b.MinX &&
        a.MinY <= b.MaxY && a.MaxY >= b.MinY &&
        a.MinZ <= b.MaxZ && a.MaxZ >= b.MinZ;

    private bool IntersectsWorld(in TerrainSampleBounds bounds) =>
        bounds.MinX < _world.WidthCells &&
        bounds.MinY < _world.HeightCells &&
        bounds.MinZ < _world.DepthCells &&
        bounds.MaxX >= 0 &&
        bounds.MaxY >= 0 &&
        bounds.MaxZ >= 0;

    private void Balance()
    {
        _balanceQueue.Clear();
        foreach (TerrainLodNodeKey leaf in _leaves)
            _balanceQueue.Enqueue(leaf);

        while (_balanceQueue.TryDequeue(out TerrainLodNodeKey leaf))
        {
            if (!_leaves.Contains(leaf))
                continue;

            for (int faceIndex = 0; faceIndex < 6; faceIndex++)
            {
                TerrainCubeFace face = (TerrainCubeFace)faceIndex;
                TerrainLodNodeKey neighbour = leaf.Neighbour(face);

                // A face-adjacent leaf two or more levels coarser violates Transvoxel's
                // 2:1 rule. Split the covering ancestor, then recheck both sides.
                for (int lod = leaf.Lod + 2; lod <= _maxLod; lod++)
                {
                    int shift = lod - leaf.Lod;
                    var ancestor = new TerrainLodNodeKey(
                        lod,
                        neighbour.X >> shift,
                        neighbour.Y >> shift,
                        neighbour.Z >> shift);

                    if (!_leaves.Remove(ancestor))
                        continue;
                    _balancedSplits++;
                    for (int child = 0; child < 8; child++)
                    {
                        TerrainLodNodeKey childKey = ancestor.Child(child);
                        if (!IntersectsWorld(childKey.Bounds(_chunkCells)))
                            continue;

                        _leaves.Add(childKey);
                        _balanceQueue.Enqueue(childKey);
                    }

                    _balanceQueue.Enqueue(leaf);
                    break;
                }
            }
        }
    }

    private void BuildCommands()
    {
        _commands.Clear();
        _prioritizedCommands.Clear();

        foreach (TerrainLodNodeKey node in _leaves)
        {
            byte transitionMask = 0;

            if (node.Lod > 0)
            {
                for (int faceIndex = 0; faceIndex < 6; faceIndex++)
                {
                    TerrainCubeFace face = (TerrainCubeFace)faceIndex;
                    TerrainLodNodeKey neighbour = node.Neighbour(face);

                    if (_leaves.Contains(neighbour))
                        continue;

                    bool coarserNeighbour = false;
                    for (int lod = node.Lod + 1; lod <= _maxLod; lod++)
                    {
                        int shift = lod - node.Lod;
                        var ancestor = new TerrainLodNodeKey(
                            lod,
                            neighbour.X >> shift,
                            neighbour.Y >> shift,
                            neighbour.Z >> shift);
                        if (_leaves.Contains(ancestor))
                        {
                            coarserNeighbour = true;
                            break;
                        }
                    }

                    if (coarserNeighbour)
                        continue;

                    TerrainLodNodeKey touchingFineChild = FaceChildProbe(neighbour, face);
                    if (_leaves.Contains(touchingFineChild))
                        transitionMask |= (byte)(1 << faceIndex);
                }
            }

            int size = node.SizeCells(_chunkCells);
            Vector3 min = _world.OriginMeters + new Vector3(
                node.X * size,
                node.Y * size,
                node.Z * size) * TerrainGrid.SampleSpacingMeters;
            Vector3 center = min +
                new Vector3(size, size, size) *
                (TerrainGrid.SampleSpacingMeters * 0.5f);
            float distanceSquared = Vector3.DistanceSquared(_camera.Position, center);

            _prioritizedCommands.Add(new TerrainLodPrioritizedCommand(
                new TerrainLodDrawCommand(node, transitionMask),
                distanceSquared));
        }

        // Capture and build near-camera nodes first. The selected leaf set still
        // covers the whole world; this only controls bounded worker queue order.
        _prioritizedCommands.Sort(static (a, b) =>
        {
            int comparison = a.DistanceSquared.CompareTo(b.DistanceSquared);
            if (comparison != 0)
                return comparison;

            comparison = a.Command.Node.Lod.CompareTo(b.Command.Node.Lod);
            if (comparison != 0)
                return comparison;

            comparison = a.Command.Node.X.CompareTo(b.Command.Node.X);
            if (comparison != 0)
                return comparison;
            comparison = a.Command.Node.Y.CompareTo(b.Command.Node.Y);
            return comparison != 0
                ? comparison
                : a.Command.Node.Z.CompareTo(b.Command.Node.Z);
        });

        foreach (TerrainLodPrioritizedCommand item in _prioritizedCommands)
            _commands.Add(item.Command);
    }

    internal static bool IsBalanced(
        ReadOnlySpan<TerrainLodDrawCommand> commands,
        int maximumLod)
    {
        var leaves = new HashSet<TerrainLodNodeKey>();
        foreach (TerrainLodDrawCommand command in commands)
            leaves.Add(command.Node);

        foreach (TerrainLodDrawCommand command in commands)
        {
            TerrainLodNodeKey node = command.Node;
            for (int faceIndex = 0; faceIndex < 6; faceIndex++)
            {
                TerrainLodNodeKey neighbour = node.Neighbour((TerrainCubeFace)faceIndex);
                for (int lod = node.Lod + 2; lod <= maximumLod; lod++)
                {
                    int shift = lod - node.Lod;
                    var ancestor = new TerrainLodNodeKey(
                        lod,
                        neighbour.X >> shift,
                        neighbour.Y >> shift,
                        neighbour.Z >> shift);
                    if (leaves.Contains(ancestor))
                        return false;
                }
            }
        }

        return true;
    }

    private void BuildPreviousSplitSet()
    {
        _previousSplitNodes.Clear();
        foreach (TerrainLodNodeKey leaf in _leaves)
        {
            TerrainLodNodeKey ancestor = leaf;
            while (ancestor.Lod < _maxLod)
            {
                ancestor = ancestor.Parent;
                _previousSplitNodes.Add(ancestor);
            }
        }
    }

    private readonly record struct TerrainLodPrioritizedCommand(
        TerrainLodDrawCommand Command,
        float DistanceSquared);

    private TerrainLodNodeKey FaceChildProbe(
        TerrainLodNodeKey neighbour,
        TerrainCubeFace face)
    {
        int x = neighbour.X << 1;
        int y = neighbour.Y << 1;
        int z = neighbour.Z << 1;
        int axis = face.Axis();

        // The neighbour's children on the side facing the current node.
        if (!face.IsPositive())
        {
            if (axis == 0) x++;
            else if (axis == 1) y++;
            else z++;
        }

        return new TerrainLodNodeKey(neighbour.Lod - 1, x, y, z);
    }

    private static void ValidateCamera(in TerrainLodCamera camera)
    {
        if (!float.IsFinite(camera.Position.X) ||
            !float.IsFinite(camera.Position.Y) ||
            !float.IsFinite(camera.Position.Z) ||
            camera.ViewportHeight <= 0 ||
            !float.IsFinite(camera.VerticalFovRadians) ||
            camera.VerticalFovRadians <= 0f ||
            camera.VerticalFovRadians >= MathF.PI ||
            !float.IsFinite(camera.TargetErrorPixels) ||
            camera.TargetErrorPixels <= 0f)
            throw new ArgumentOutOfRangeException(nameof(camera));
    }
}
