using System.Buffers;
using System.Numerics;

using RimClone.Engine.Diagnostics;

namespace RimClone.Engine.Terrain;

internal sealed class TerrainLodChunkSamples : IDisposable
{
    public TerrainLodNodeKey Node { get; }
    public int ChunkCells { get; }
    public int LodStep { get; }
    public int PointsPerAxis { get; }
    public int MainSampleCount => PointsPerAxis * PointsPerAxis * PointsPerAxis;
    public int FaceSheetSampleCount
    {
        get
        {
            int points = 2 * ChunkCells + 1;
            return points * points;
        }
    }
    public int MinVoxelX { get; }
    public int MinVoxelY { get; }
    public int MinVoxelZ { get; }
    public Vector3 OriginMeters { get; }
    public long SourceVersion { get; }
    public byte TransitionMask { get; }
    private readonly float[]? _main;
    public float[] Main => _main ?? Array.Empty<float>();
    public float[][] FaceSheets { get; } = new float[6][];

    private readonly TerrainTileSnapshot _source;
    private bool _mainDetached;
    private bool _disposed;

    private TerrainLodChunkSamples(
        TerrainTileSnapshot source,
        TerrainLodNodeKey node,
        int chunkCells,
        byte transitionMask,
        int minVoxelX,
        int minVoxelY,
        int minVoxelZ,
        float[]? main)
    {
        _source = source;
        Node = node;
        ChunkCells = chunkCells;
        TransitionMask = transitionMask;
        LodStep = 1 << node.Lod;
        PointsPerAxis = chunkCells + 3;
        MinVoxelX = minVoxelX;
        MinVoxelY = minVoxelY;
        MinVoxelZ = minVoxelZ;
        OriginMeters = source.OriginMeters;
        SourceVersion = source.Version;
        _main = main;
    }

    public float MainAt(int x, int y, int z) =>
        Main[x + PointsPerAxis * (y + PointsPerAxis * z)];

    public Vector3 GradientAt(int x, int y, int z) => new(
        MainAt(x + 1, y, z) - MainAt(x - 1, y, z),
        MainAt(x, y + 1, z) - MainAt(x, y - 1, z),
        MainAt(x, y, z + 1) - MainAt(x, y, z - 1));

    public float SampleFineSigned(int x, int y, int z) =>
        -_source.GetDensity(x, y, z);

    public ushort GetMaterial(int x, int y, int z)
    {
        ushort material = _source.GetMaterialId(x, y, z, knownSolid: true);
        return material == 0 ? (ushort)1 : material;
    }

    public ushort GetFlags(int x, int y, int z) => _source.GetFlags(x, y, z);

    public Vector3 ToWorld(Vector3 localVoxelPosition) =>
        OriginMeters + new Vector3(
            MinVoxelX + localVoxelPosition.X,
            MinVoxelY + localVoxelPosition.Y,
            MinVoxelZ + localVoxelPosition.Z) * TerrainGrid.SampleSpacingMeters;

    public TerrainTileSnapshot Source => _source;

    public TerrainGpuSourceSampleBlock DetachMainForGpuMeshing()
    {
        if (_disposed || _mainDetached)
            throw new InvalidOperationException("Main SDF samples are no longer owned by this capture.");

        bool evaluateProceduralSdfOnGpu =
            TerrainGpuSourceSampleBlock.ProceduralSdfEnabled &&
            TransitionMask == 0 &&
            _source.CanEvaluateProceduralSdfOnGpu;

        // The cache key uses only intersecting edited 16³ pages, never the full sample array.
        ulong editContentHash = _source.GetEditedContentHash(
            MinVoxelX, MinVoxelY, MinVoxelZ, PointsPerAxis, LodStep);
        uint[]? materialFlags = evaluateProceduralSdfOnGpu
            ? null
            : ArrayPool<uint>.Shared.Rent(MainSampleCount);
        uint[]? editOverrides = evaluateProceduralSdfOnGpu && editContentHash != 0
            ? ArrayPool<uint>.Shared.Rent(checked(MainSampleCount * 3))
            : null;
        try
        {
            if (editOverrides is not null)
            {
                _source.CopyGpuEditOverrides(
                    editOverrides.AsSpan(0, MainSampleCount * 3),
                    PointsPerAxis,
                    MinVoxelX,
                    MinVoxelY,
                    MinVoxelZ,
                    LodStep);
            }

            if (materialFlags is not null)
            {
                if (_source.HasStoredBlocks)
                {
                    int p = PointsPerAxis;
                    for (int z = 0; z < p; z++)
                    {
                        int voxelZ = MinVoxelZ + (z - 1) * LodStep;
                        for (int y = 0; y < p; y++)
                        {
                            int voxelY = MinVoxelY + (y - 1) * LodStep;
                            int row = p * (y + p * z);
                            for (int x = 0; x < p; x++)
                            {
                                int sampleIndex = row + x;
                                if (Main[sampleIndex] >= 0f)
                                {
                                    materialFlags[sampleIndex] = 0;
                                    continue;
                                }

                                int voxelX = MinVoxelX + (x - 1) * LodStep;
                                ushort material = _source.GetMaterialId(
                                    voxelX, voxelY, voxelZ, knownSolid: true);
                                ushort flags = _source.GetFlags(voxelX, voxelY, voxelZ);
                                materialFlags[sampleIndex] =
                                    (material == 0 ? 1u : material) | ((uint)flags << 16);
                            }
                        }
                    }
                }
                else
                {
                    // Zero selects the deterministic procedural material resolver
                    // in the regular-cell compute shader.
                    Array.Clear(materialFlags, 0, MainSampleCount);
                }
            }

            var samples = new TerrainGpuSourceSampleBlock(
                _main,
                materialFlags,
                MainSampleCount,
                ChunkCells,
                PointsPerAxis,
                Node,
                SourceVersion,
                MinVoxelX,
                MinVoxelY,
                MinVoxelZ,
                LodStep,
                OriginMeters,
                TerrainGrid.SampleSpacingMeters,
                TransitionMask,
                _source.WidthMeters,
                _source.DepthMeters,
                evaluateProceduralSdfOnGpu,
                _source.WidthSamples,
                _source.HeightSamples,
                _source.DepthSamples,
                editOverrides,
                editContentHash);

            _mainDetached = true;
            materialFlags = null;
            editOverrides = null;
            return samples;
        }
        finally
        {
            if (materialFlags is not null)
                ArrayPool<uint>.Shared.Return(materialFlags, clearArray: false);
            if (editOverrides is not null)
                ArrayPool<uint>.Shared.Return(editOverrides, clearArray: false);
        }
    }

    public TerrainGpuSourceSampleBlock DetachMainForGpuClassification()
    {
        if (_disposed || _mainDetached)
            throw new InvalidOperationException("Main SDF samples are no longer owned by this capture.");

        _mainDetached = true;
        return new TerrainGpuSourceSampleBlock(
            Main, MainSampleCount, ChunkCells, PointsPerAxis, Node, SourceVersion);
    }

    public static TerrainLodChunkSamples Capture(
        TerrainTileSnapshot source,
        TerrainLodNodeKey node,
        int chunkCells,
        byte transitionMask)
    {
        long samplingStarted = TerrainDiagnostics.BeginStage();
        ArgumentNullException.ThrowIfNull(source);
        if (node.Lod < 0 || chunkCells < 4)
            throw new ArgumentOutOfRangeException(nameof(node));

        int step = 1 << node.Lod;
        int minX = checked(node.X * chunkCells * step);
        int minY = checked(node.Y * chunkCells * step);
        int minZ = checked(node.Z * chunkCells * step);
        int p = chunkCells + 3;
        bool gpuProceduralSdf =
            TerrainGpuSourceSampleBlock.ProceduralSdfEnabled &&
            transitionMask == 0 &&
            source.CanEvaluateProceduralSdfOnGpu;
        bool captureCpuReference =
            !gpuProceduralSdf ||
            TerrainGpuSourceSampleBlock.ProceduralSdfValidationEnabled;
        float[]? main = captureCpuReference
            ? ArrayPool<float>.Shared.Rent(checked(p * p * p))
            : null;
        var samples = new TerrainLodChunkSamples(
            source, node, chunkCells, transitionMask,
            minX, minY, minZ, main);

        try
        {
            if (main is not null)
            {
                // Optional validation mode captures a CPU reference while the
                // GPU independently evaluates the procedural field.
                for (int z = 0; z < p; z++)
                {
                    int voxelZ = minZ + (z - 1) * step;
                    for (int y = 0; y < p; y++)
                    {
                        int voxelY = minY + (y - 1) * step;
                        int row = p * (y + p * z);
                        for (int x = 0; x < p; x++)
                        {
                            int voxelX = minX + (x - 1) * step;
                            main[row + x] = -source.GetDensity(voxelX, voxelY, voxelZ);
                        }
                    }
                }
            }

            if (node.Lod > 0 && transitionMask != 0)
            {
                for (int face = 0; face < 6; face++)
                {
                    if ((transitionMask & (1 << face)) != 0)
                        samples.FaceSheets[face] = SampleFaceSheet(samples, (TerrainCubeFace)face);
                }
            }

            TerrainDiagnostics.RecordStage(
                TerrainProfileStage.SdfSampling,
                samplingStarted);
            return samples;
        }
        catch
        {
            TerrainDiagnostics.RecordStage(
                TerrainProfileStage.SdfSampling,
                samplingStarted);
            samples.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (!_mainDetached && _main is not null)
            ArrayPool<float>.Shared.Return(_main, clearArray: false);
        for (int face = 0; face < FaceSheets.Length; face++)
        {
            float[]? sheet = FaceSheets[face];
            if (sheet is null)
                continue;

            FaceSheets[face] = null!;
            ArrayPool<float>.Shared.Return(sheet, clearArray: false);
        }
    }

    private static float[] SampleFaceSheet(
        TerrainLodChunkSamples samples,
        TerrainCubeFace face)
    {
        int n = samples.ChunkCells;
        int fineStep = samples.LodStep >> 1;
        int points = 2 * n + 1;
        var sheet = ArrayPool<float>.Shared.Rent(points * points);

        try
        {
            int axisN = face.Axis();
            int axisU = axisN == 0 ? 1 : 0;
            int axisV = axisN == 2 ? 1 : 2;
            int plane = face.IsPositive() ? n * samples.LodStep : 0;

            Span<int> voxel = stackalloc int[3];
            voxel[axisN] = Axis(samples.MinVoxelX, samples.MinVoxelY, samples.MinVoxelZ, axisN) + plane;

            for (int v = 0; v < points; v++)
            {
                voxel[axisV] = Axis(samples.MinVoxelX, samples.MinVoxelY, samples.MinVoxelZ, axisV) + v * fineStep;
                for (int u = 0; u < points; u++)
                {
                    voxel[axisU] = Axis(samples.MinVoxelX, samples.MinVoxelY, samples.MinVoxelZ, axisU) + u * fineStep;
                    sheet[u + v * points] = -samples._source.GetDensity(voxel[0], voxel[1], voxel[2]);
                }
            }

            return sheet;
        }
        catch
        {
            ArrayPool<float>.Shared.Return(sheet, clearArray: false);
            throw;
        }
    }

    private static int Axis(int x, int y, int z, int axis) =>
        axis == 0 ? x : axis == 1 ? y : z;
}

internal sealed class TerrainLodMeshBuffers
{
    public readonly List<Vector3> Positions = new(4096);
    public readonly List<Vector3> Normals = new(4096);
    public readonly List<int> Indices = new(12288);
    public readonly List<ushort> MaterialIds = new(4096);
    public readonly List<ushort> Flags = new(4096);

    public bool IsEmpty => Indices.Count == 0;

    public void Clear()
    {
        Positions.Clear();
        Normals.Clear();
        Indices.Clear();
        MaterialIds.Clear();
        Flags.Clear();
    }

    public void AddTriangle(
        int a,
        int b,
        int c,
        ushort material,
        ushort flags,
        bool flip)
    {
        if (a == b || b == c || a == c)
            return;

        if (flip)
        {
            Indices.Add(a);
            Indices.Add(c);
            Indices.Add(b);
        }
        else
        {
            Indices.Add(a);
            Indices.Add(b);
            Indices.Add(c);
        }

        MaterialIds.Add(material == 0 ? (ushort)1 : material);
        Flags.Add(flags);
    }
}
