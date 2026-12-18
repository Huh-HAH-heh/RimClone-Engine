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
    private int _maxLod;
    private readonly HashSet<TerrainLodNodeKey> _leaves = new();
    private readonly HashSet<TerrainLodNodeKey> _previousSplitNodes = new();
    private readonly HashSet<TerrainLodNodeKey> _nextSplitNodes = new();
    private readonly Queue<TerrainLodNodeKey> _balanceQueue = new();
    private readonly List<TerrainLodDrawCommand> _commands = new();
    private readonly List<TerrainLodPrioritizedCommand> _prioritizedCommands = new();
    // The 4,608 m world has 324 root nodes at the default 32 * 8 m root
    // size. A fully expanded 3-level octree contains at most 189,540 nodes.
    // Retain that complete working set; clearing at 65k caused repeated 27-probe
    // SDF evaluations whenever the camera triggered another selection.
    private readonly Dictionary<TerrainLodNodeKey, float> _fieldErrorCache = new(262_144);
    private readonly Dictionary<TerrainLodNodeKey, int> _featureLodCache = new(262_144);
    private long _fieldErrorSourceVersion = -1;

    private TerrainLodSelectionSnapshot _world = null!;
    private TerrainLodCamera _camera;
    private Func<TerrainSampleBounds, int>? _maximumAllowedLod;
    private float _inverseProjectionScale;
    private int _balancedSplits;
    private double _maximumProjectedError;

    public int MaximumLod => _maxLod;

    public void SetMaximumLod(int maximumLod)
    {
        if (maximumLod is < 1 or > 3)
            throw new ArgumentOutOfRangeException(nameof(maximumLod));
        if (_maxLod == maximumLod)
            return;

        _maxLod = maximumLod;
        _previousSplitNodes.Clear();
        _fieldErrorCache.Clear();
        _featureLodCache.Clear();
    }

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
        return Select(world.CaptureLodSelectionSnapshot(), camera, maximumAllowedLod);
    }

    public TerrainLodSelectionResult Select(
        TerrainLodSelectionSnapshot world,
        in TerrainLodCamera camera,
        Func<TerrainSampleBounds, int>? maximumAllowedLod = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        ValidateCamera(camera);

        _world = world;
        if (_fieldErrorSourceVersion != world.Version)
        {
            _fieldErrorCache.Clear();
            _featureLodCache.Clear();
            _fieldErrorSourceVersion = world.Version;
        }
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

        return new TerrainLodSelectionResult(
            _commands.ToArray(),
            statistics,
            ComputeSelectionSignature(_commands),
            new HashSet<TerrainLodDrawCommand>(_commands),
            BuildNodeLookup(_commands));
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

    private void Visit(in TerrainLodNodeKey node)
    {
        TerrainSampleBounds bounds = node.Bounds(_chunkCells);
        if (!IntersectsWorld(bounds))
            return;

        if (!_featureLodCache.TryGetValue(node, out int allowedLod))
        {
            allowedLod = _world.GetMaximumAllowedLod(node, _chunkCells, _maxLod);
            if (_maximumAllowedLod is not null)
                allowedLod = Math.Min(allowedLod, _maximumAllowedLod(bounds));
            _featureLodCache.Add(node, allowedLod);
        }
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

        Span<float> corners = stackalloc float[8];
        for (int corner = 0; corner < 8; corner++)
        {
            int x = (corner & 1) == 0 ? minX : maxX;
            int y = (corner & 2) == 0 ? minY : maxY;
            int z = (corner & 4) == 0 ? minZ : maxZ;
            corners[corner] = _world.GetDensity(x, y, z);
        }

        float maximumError = 0f;
        for (int iz = 1; iz <= 3; iz++)
        for (int iy = 1; iy <= 3; iy++)
        for (int ix = 1; ix <= 3; ix++)
        {
            float tx = ix * 0.25f;
            float ty = iy * 0.25f;
            float tz = iz * 0.25f;
            int x = minX + size * ix / 4;
            int y = minY + size * iy / 4;
            int z = minZ + size * iz / 4;

            float actual = _world.GetDensity(x, y, z);
            float interpolated = Trilinear(corners, tx, ty, tz);
            maximumError = Math.Max(maximumError, MathF.Abs(actual - interpolated));
        }

        float minimumError = (1 << node.Lod) *
            TerrainGrid.SampleSpacingMeters * 0.08f;
        float error = Math.Max(maximumError, minimumError);
        _fieldErrorCache.Add(node, error);
        return error;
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
