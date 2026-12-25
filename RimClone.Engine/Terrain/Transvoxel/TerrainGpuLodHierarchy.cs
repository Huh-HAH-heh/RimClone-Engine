using System.Numerics;
using System.Runtime.InteropServices;

namespace RimClone.Engine.Terrain;

[Flags]
internal enum TerrainGpuLodNodeFlags : uint
{
    None = 0,
    Valid = 1u << 0,
    HasSurface = 1u << 1,
    ForceSplit = 1u << 2,
    Edited = 1u << 3,
    TopologyMismatch = 1u << 4,
    ApproximateSurfaceFree = 1u << 5
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct TerrainGpuLodNode
{
    public uint ParentIndex;
    public uint ChildBaseIndex;
    public uint RootIndex;
    public uint Lod;
    public int X;
    public int Y;
    public int Z;
    public TerrainGpuLodNodeFlags Flags;
    public float WorldErrorMeters;
    public uint MaximumAllowedLod;
    public uint CellSize;
    public uint Reserved;
}

internal sealed class TerrainGpuLodHierarchyData
{
    public const uint MissingNode = uint.MaxValue;

    public TerrainGpuLodNode[] Nodes { get; }
    public int RootsX { get; }
    public int RootsY { get; }
    public int RootsZ { get; }
    public int RootSizeCells { get; }
    public int ChunkCells { get; }
    public int MaximumLod { get; }
    public int WorldWidthCells { get; }
    public int WorldHeightCells { get; }
    public int WorldDepthCells { get; }
    public Vector3 OriginMeters { get; }
    public long SourceVersion { get; }
    public int RootCount => checked(RootsX * RootsY * RootsZ);
    public int NodesPerRoot { get; }

    public TerrainGpuLodHierarchyData(
        TerrainGpuLodNode[] nodes,
        int rootsX,
        int rootsY,
        int rootsZ,
        int rootSizeCells,
        int chunkCells,
        int maximumLod,
        int worldWidthCells,
        int worldHeightCells,
        int worldDepthCells,
        Vector3 originMeters,
        long sourceVersion,
        int nodesPerRoot)
    {
        Nodes = nodes;
        RootsX = rootsX;
        RootsY = rootsY;
        RootsZ = rootsZ;
        RootSizeCells = rootSizeCells;
        ChunkCells = chunkCells;
        MaximumLod = maximumLod;
        WorldWidthCells = worldWidthCells;
        WorldHeightCells = worldHeightCells;
        WorldDepthCells = worldDepthCells;
        OriginMeters = originMeters;
        SourceVersion = sourceVersion;
        NodesPerRoot = nodesPerRoot;
    }
}

/// <summary>
/// Creates immutable world topology and per-node source-field bounds once per
/// source revision. Camera-dependent split decisions are deliberately absent:
/// the GPU traverses this persistent tree for every camera update.
/// </summary>
internal static class TerrainGpuLodHierarchyBuilder
{
    private static readonly int[] LevelOffsets = [0, 1, 9, 73];

    public static TerrainGpuLodHierarchyData Build(
        TerrainLodSelectionSnapshot source,
        TerrainSourceHierarchy.SharedNodeCache sharedNodeCache,
        int chunkCells,
        int maximumLod)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(sharedNodeCache);
        if (chunkCells is < 4 or > 32 || (chunkCells & (chunkCells - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(chunkCells));
        if (maximumLod is < 0 or > 3)
            throw new ArgumentOutOfRangeException(nameof(maximumLod));

        int rootSize = checked(chunkCells << maximumLod);
        int rootsX = DivideRoundUp(source.WidthCells, rootSize);
        int rootsY = DivideRoundUp(source.HeightCells, rootSize);
        int rootsZ = DivideRoundUp(source.DepthCells, rootSize);
        int nodesPerRoot = checked((1 << (3 * (maximumLod + 1))) - 1) / 7;
        int rootCount = checked(rootsX * rootsY * rootsZ);
        var nodes = new TerrainGpuLodNode[checked(rootCount * nodesPerRoot)];

        for (int rootZ = 0; rootZ < rootsZ; rootZ++)
        for (int rootY = 0; rootY < rootsY; rootY++)
        for (int rootX = 0; rootX < rootsX; rootX++)
        {
            int rootIndex = rootX + rootsX * (rootY + rootsY * rootZ);
            int rootBase = checked(rootIndex * nodesPerRoot);

            for (int depth = 0; depth <= maximumLod; depth++)
            {
                int nodeCountAtDepth = 1 << (depth * 3);
                int levelOffset = LevelOffsets[depth];
                int childOffset = depth < maximumLod
                    ? LevelOffsets[depth + 1]
                    : -1;
                int lod = maximumLod - depth;
                int cellSize = checked(chunkCells << lod);

                for (int path = 0; path < nodeCountAtDepth; path++)
                {
                    int localX = DecodeAxis(path, depth, 0);
                    int localY = DecodeAxis(path, depth, 1);
                    int localZ = DecodeAxis(path, depth, 2);
                    int nodeX = checked(rootX * (1 << depth) + localX);
                    int nodeY = checked(rootY * (1 << depth) + localY);
                    int nodeZ = checked(rootZ * (1 << depth) + localZ);
                    int minX = checked(nodeX * cellSize);
                    int minY = checked(nodeY * cellSize);
                    int minZ = checked(nodeZ * cellSize);
                    bool intersectsWorld =
                        minX < source.WidthCells &&
                        minY < source.HeightCells &&
                        minZ < source.DepthCells;

                    uint index = checked((uint)(rootBase + levelOffset + path));
                    uint parentIndex = depth == 0
                        ? TerrainGpuLodHierarchyData.MissingNode
                        : checked((uint)(rootBase + LevelOffsets[depth - 1] + (path >> 3)));
                    uint firstChild = depth == maximumLod
                        ? TerrainGpuLodHierarchyData.MissingNode
                        : checked((uint)(rootBase + childOffset + path * 8));

                    TerrainGpuLodNodeFlags flags = intersectsWorld
                        ? TerrainGpuLodNodeFlags.Valid
                        : TerrainGpuLodNodeFlags.None;
                    float worldError = 0f;
                    int allowedLod = maximumLod;

                    if (intersectsWorld)
                    {
                        var lodNode = new TerrainLodNodeKey(lod, nodeX, nodeY, nodeZ);
                        int sourceLevel = BitOperations.Log2((uint)cellSize);
                        var sourceKey = new TerrainSourceNodeKey(
                            minX, minY, minZ, checked((byte)sourceLevel));

                        TerrainSourceHierarchy.CachedNodeEvaluation evaluation =
                            sharedNodeCache.GetOrAdd(source, sourceKey, source.Version);
                        TerrainNodeSummary summary = evaluation.Summary;
                        TerrainSourceHierarchy.TerrainAdaptiveSampleAnalysis analysis =
                            evaluation.Analysis;

                        bool provenEmpty =
                            summary.Classification is
                                TerrainNodeClassification.ProvenSolid or
                                TerrainNodeClassification.ProvenAir;
                        bool edited = (summary.RefinementReason &
                            TerrainNodeRefinementReason.EditedData) != 0;
                        bool potentialFeature = (summary.RefinementReason &
                            (TerrainNodeRefinementReason.PotentialCave |
                             TerrainNodeRefinementReason.PotentialCliff)) != 0;
                        bool canCollapse =
                            !edited &&
                            !analysis.HasMaterialBoundary &&
                            (!potentialFeature || cellSize <= 4) &&
                            !analysis.HasMixedSigns &&
                            !analysis.SignMismatch &&
                            analysis.NearestSurfaceDistance >
                                analysis.MaxDensityResidual + 0.35f;

                        if (!provenEmpty && canCollapse)
                            flags |= TerrainGpuLodNodeFlags.ApproximateSurfaceFree;
                        else if (!provenEmpty)
                        {
                            flags |= TerrainGpuLodNodeFlags.HasSurface;
                            worldError = analysis.MaxSurfaceErrorMeters;
                        }

                        if (edited)
                            flags |= TerrainGpuLodNodeFlags.Edited;

                        allowedLod = source.GetMaximumAllowedLod(
                            lodNode, chunkCells, maximumLod);

                        bool topologyMismatch = analysis.SignMismatch;
                        if (topologyMismatch)
                            flags |= TerrainGpuLodNodeFlags.TopologyMismatch;

                        if (lod > allowedLod || topologyMismatch)
                            flags |= TerrainGpuLodNodeFlags.ForceSplit;
                    }

                    nodes[index] = new TerrainGpuLodNode
                    {
                        ParentIndex = parentIndex,
                        ChildBaseIndex = firstChild,
                        RootIndex = checked((uint)rootIndex),
                        Lod = checked((uint)lod),
                        X = nodeX,
                        Y = nodeY,
                        Z = nodeZ,
                        Flags = flags,
                        WorldErrorMeters = worldError,
                        MaximumAllowedLod = checked((uint)allowedLod),
                        CellSize = checked((uint)cellSize),
                        Reserved = 0u
                    };
                }
            }
        }

        return new TerrainGpuLodHierarchyData(
            nodes,
            rootsX,
            rootsY,
            rootsZ,
            rootSize,
            chunkCells,
            maximumLod,
            source.WidthCells,
            source.HeightCells,
            source.DepthCells,
            source.OriginMeters,
            source.Version,
            nodesPerRoot);
    }

    private static int DecodeAxis(int path, int depth, int axis)
    {
        int result = 0;
        for (int bit = 0; bit < depth; bit++)
            result |= (int)((path >> (bit * 3 + axis)) & 1) << bit;
        return result;
    }

    private static int DivideRoundUp(int value, int divisor) =>
        checked((value + divisor - 1) / divisor);
}

internal readonly record struct TerrainGpuLodHierarchyBuildResult(
    long SourceVersion,
    int MaximumLod,
    TerrainGpuLodHierarchyData? Data,
    Exception? Error);

/// <summary>
/// Coalesces source-revision hierarchy rebuilds. The worker only prepares static
/// source metadata; it never receives camera motion or chooses visible leaves.
/// </summary>
internal sealed class TerrainGpuLodHierarchyWorker : IAsyncDisposable
{
    private readonly System.Threading.Channels.Channel<Request> _requests =
        System.Threading.Channels.Channel.CreateBounded<Request>(
            new System.Threading.Channels.BoundedChannelOptions(1)
            {
                FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = true,
                AllowSynchronousContinuations = false
            });
    private readonly System.Threading.Channels.Channel<TerrainGpuLodHierarchyBuildResult> _completed =
        System.Threading.Channels.Channel.CreateBounded<TerrainGpuLodHierarchyBuildResult>(
            new System.Threading.Channels.BoundedChannelOptions(1)
            {
                FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = true,
                AllowSynchronousContinuations = false
            });
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _worker;

    private readonly record struct Request(
        TerrainLodSelectionSnapshot Snapshot,
        TerrainSourceHierarchy.SharedNodeCache Cache,
        int ChunkCells,
        int MaximumLod);

    public TerrainGpuLodHierarchyWorker() =>
        _worker = Task.Run(WorkerLoopAsync);

    public bool TryRequest(
        TerrainLodSelectionSnapshot snapshot,
        TerrainSourceHierarchy.SharedNodeCache cache,
        int chunkCells,
        int maximumLod) =>
        _requests.Writer.TryWrite(new Request(snapshot, cache, chunkCells, maximumLod));

    public bool TryDequeue(out TerrainGpuLodHierarchyBuildResult result) =>
        _completed.Reader.TryRead(out result);

    private async Task WorkerLoopAsync()
    {
        try
        {
            await foreach (Request request in
                _requests.Reader.ReadAllAsync(_shutdown.Token).ConfigureAwait(false))
            {
                try
                {
                    TerrainGpuLodHierarchyData data = TerrainGpuLodHierarchyBuilder.Build(
                        request.Snapshot,
                        request.Cache,
                        request.ChunkCells,
                        request.MaximumLod);
                    _completed.Writer.TryWrite(new TerrainGpuLodHierarchyBuildResult(
                        request.Snapshot.Version,
                        request.MaximumLod,
                        data,
                        null));
                }
                catch (Exception exception)
                {
                    _completed.Writer.TryWrite(new TerrainGpuLodHierarchyBuildResult(
                        request.Snapshot.Version,
                        request.MaximumLod,
                        null,
                        exception));
                }
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
        finally
        {
            _completed.Writer.TryComplete();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _requests.Writer.TryComplete();
        _shutdown.Cancel();
        try
        {
            await _worker.ConfigureAwait(false);
        }
        finally
        {
            _shutdown.Dispose();
        }
    }
}
