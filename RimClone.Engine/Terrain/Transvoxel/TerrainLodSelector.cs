using System.Numerics;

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
    private readonly int _maxLod;
    private readonly HashSet<TerrainLodNodeKey> _leaves = new();
    private readonly HashSet<TerrainLodNodeKey> _previousSplitNodes = new();
    private readonly HashSet<TerrainLodNodeKey> _nextSplitNodes = new();
    private readonly Queue<TerrainLodNodeKey> _balanceQueue = new();
    private readonly List<TerrainLodDrawCommand> _commands = new();

    private TerrainWorldData _world = null!;
    private TerrainLodCamera _camera;
    private Func<TerrainSampleBounds, int>? _maximumAllowedLod;
    private float _inverseProjectionScale;
    private int _balancedSplits;
    private double _maximumProjectedError;

    public TerrainLodSelector(int chunkCells = 32, int maxLod = 3)
    {
        if (chunkCells is < 4 or > 32 || (chunkCells & (chunkCells - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(chunkCells), "Chunk cells must be a power of two from 4 through 32.");
        if (maxLod is < 1 or > 3)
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
        ValidateCamera(camera);

        _world = world;
        _camera = camera;
        _maximumAllowedLod = maximumAllowedLod;
        _inverseProjectionScale =
            camera.ViewportHeight /
            (2f * MathF.Tan(camera.VerticalFovRadians * 0.5f));
        _balancedSplits = 0;
        _maximumProjectedError = 0d;

        _leaves.Clear();
        _commands.Clear();
        _balanceQueue.Clear();
        _nextSplitNodes.Clear();

        int rootSize = checked(_chunkCells << _maxLod);
        int rootMinX = 0;
        int rootMinY = 0;
        int rootMinZ = 0;
        int rootMaxX = (world.WidthCells - 1) / rootSize;
        int rootMaxY = (world.HeightCells - 1) / rootSize;
        int rootMaxZ = (world.DepthCells - 1) / rootSize;
        int roots = 0;

        // Scan the complete finite world. There is deliberately no camera-radius
        // or frustum exclusion here; the camera determines only each leaf's detail.
        for (int z = rootMinZ; z <= rootMaxZ; z++)
        for (int y = rootMinY; y <= rootMaxY; y++)
        for (int x = rootMinX; x <= rootMaxX; x++)
        {
            var root = new TerrainLodNodeKey(_maxLod, x, y, z);
            Visit(root);
            roots++;
        }

        Balance();
        BuildCommands();
        BuildPreviousSplitSet();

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
            roots,
            _leaves.Count,
            _balancedSplits,
            lod0,
            lod1,
            lod2,
            lod3,
            _maximumProjectedError);

        // Preserve the old split set until the next selection. Swap the sets rather
        // than allocating a second collection every camera update.
        _previousSplitNodes.Clear();
        foreach (TerrainLodNodeKey node in _nextSplitNodes)
            _previousSplitNodes.Add(node);

        return new TerrainLodSelectionResult(_commands.ToArray(), statistics);
    }

    private void Visit(in TerrainLodNodeKey node)
    {
        TerrainSampleBounds bounds = node.Bounds(_chunkCells);
        if (!IntersectsWorld(bounds))
            return;

        int allowedLod = _world.GetMaximumAllowedLod(node, _chunkCells, _maxLod);
        if (_maximumAllowedLod is not null)
            allowedLod = Math.Min(allowedLod, _maximumAllowedLod(bounds));
        allowedLod = Math.Clamp(allowedLod, 0, _maxLod);

        float projectedError = EstimateProjectedError(node);
        _maximumProjectedError = Math.Max(_maximumProjectedError, projectedError);

        bool wasPreviouslySplit = _previousSplitNodes.Contains(node);
        float threshold = _camera.TargetErrorPixels *
            (wasPreviouslySplit ? 0.70f : 1.20f);

        bool mustSplitForFeature = node.Lod > allowedLod;
        bool mustSplitForPixels = node.Lod > 0 && projectedError > threshold;

        if (node.Lod > 0 && (mustSplitForFeature || mustSplitForPixels))
        {
            _nextSplitNodes.Add(node);
            for (int child = 0; child < 8; child++)
                Visit(node.Child(child));
            return;
        }

        _leaves.Add(node);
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

        // Half a source cell is the geometric deviation budget for a sampled
        // surface. This conservative estimate is intentionally not a curvature proof.
        float worldError = step * TerrainGrid.SampleSpacingMeters * 0.5f;
        return worldError * _inverseProjectionScale / depth;
    }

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

                    _nextSplitNodes.Add(ancestor);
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

            _commands.Add(new TerrainLodDrawCommand(node, transitionMask));
        }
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
        _nextSplitNodes.Clear();
        foreach (TerrainLodNodeKey leaf in _leaves)
        {
            TerrainLodNodeKey ancestor = leaf;
            while (ancestor.Lod < _maxLod)
            {
                ancestor = ancestor.Parent;
                _nextSplitNodes.Add(ancestor);
            }
        }
    }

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
