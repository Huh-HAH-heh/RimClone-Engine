using System.Buffers;
using System.Numerics;
using System.Threading;

using RimClone.Engine.Graphics;

namespace RimClone.Engine.Terrain;

/// <summary>
/// Owns one immutable SDF input block until it has been copied into GPU storage.
/// Main samples use the CPU Transvoxel sign convention (negative = solid).
/// GPU SDF jobs may also carry sparse 16³ edit overrides (density + material/flags).
/// </summary>
internal sealed class TerrainGpuSourceSampleBlock : IDisposable
{
    private static int _meshEnabled =
        string.Equals(
            Environment.GetEnvironmentVariable("RIMCLONE_GPU_TERRAIN_MESH"),
            "1",
            StringComparison.Ordinal) ? 1 : 0;

    internal static bool MeshEnabled =>
        Volatile.Read(ref _meshEnabled) != 0;

    internal static void DisableMesh() =>
        Volatile.Write(ref _meshEnabled, 0);

    private static int _proceduralSdfEnabled;

    internal static readonly bool ProceduralSdfRequested =
        MeshEnabled &&
        string.Equals(
            Environment.GetEnvironmentVariable("RIMCLONE_GPU_TERRAIN_SDF"),
            "1",
            StringComparison.Ordinal);

    internal static readonly bool ProceduralSdfValidationEnabled =
        string.Equals(
            Environment.GetEnvironmentVariable("RIMCLONE_GPU_TERRAIN_SDF_VALIDATE"),
            "1",
            StringComparison.Ordinal);

    internal static bool ProceduralSdfEnabled =>
        Volatile.Read(ref _proceduralSdfEnabled) != 0;

    internal static void EnableProceduralSdf() =>
        Volatile.Write(ref _proceduralSdfEnabled, 1);

    internal static void DisableProceduralSdf() =>
        Volatile.Write(ref _proceduralSdfEnabled, 0);

    private static int _classifierEnabled =
        string.Equals(
            Environment.GetEnvironmentVariable("RIMCLONE_GPU_TERRAIN_CLASSIFY"),
            "1",
            StringComparison.Ordinal) ? 1 : 0;

    internal static bool CaptureEnabled =>
        MeshEnabled || Volatile.Read(ref _classifierEnabled) != 0;

    internal static void DisableClassifier() =>
        Volatile.Write(ref _classifierEnabled, 0);

    private float[]? _samples;
    private uint[]? _materialFlags;
    private uint[]? _editOverrides;

    public int SampleCount { get; }
    public int ChunkCells { get; }
    public int PointsPerAxis { get; }
    public TerrainLodNodeKey Node { get; }
    public long SourceVersion { get; }
    public int MinVoxelX { get; }
    public int MinVoxelY { get; }
    public int MinVoxelZ { get; }
    public int LodStep { get; }
    public byte TransitionMask { get; }
    public Vector3 OriginMeters { get; }
    public float SampleSpacingMeters { get; }
    public float WidthMeters { get; }
    public float DepthMeters { get; }
    public bool EvaluateProceduralSdfOnGpu { get; }
    public int WidthSamples { get; }
    public int HeightSamples { get; }
    public int DepthSamples { get; }
    public int ActiveCellCount { get; }
    public int RequiredTriangleCount { get; }
    public bool HasCpuCountReference { get; }
    public ulong GeometryHash { get; }
    public Vector3 BoundsMin { get; }
    public Vector3 BoundsMax { get; }

    public ReadOnlySpan<float> Samples
    {
        get
        {
            if (EvaluateProceduralSdfOnGpu)
                return ReadOnlySpan<float>.Empty;
            float[] samples = _samples
                ?? throw new ObjectDisposedException(nameof(TerrainGpuSourceSampleBlock));
            return samples.AsSpan(0, SampleCount);
        }
    }

    public ReadOnlySpan<uint> MaterialFlags
    {
        get
        {
            if (EvaluateProceduralSdfOnGpu)
                return ReadOnlySpan<uint>.Empty;
            uint[] materialFlags = _materialFlags
                ?? throw new ObjectDisposedException(nameof(TerrainGpuSourceSampleBlock));
            return materialFlags.AsSpan(0, SampleCount);
        }
    }

    public ReadOnlySpan<uint> EditOverrides =>
        _editOverrides is null
            ? ReadOnlySpan<uint>.Empty
            : _editOverrides.AsSpan(0, checked(SampleCount * 3));

    public TerrainGpuSourceSampleBlock(
        float[] samples,
        int sampleCount,
        int chunkCells,
        int pointsPerAxis,
        TerrainLodNodeKey node,
        long sourceVersion)
        : this(
            samples, null, sampleCount, chunkCells, pointsPerAxis, node,
            sourceVersion, 0, 0, 0, 1, Vector3.Zero, 1f, 0)
    {
    }

    public TerrainGpuSourceSampleBlock(
        float[]? samples,
        uint[]? materialFlags,
        int sampleCount,
        int chunkCells,
        int pointsPerAxis,
        TerrainLodNodeKey node,
        long sourceVersion,
        int minVoxelX,
        int minVoxelY,
        int minVoxelZ,
        int lodStep,
        Vector3 originMeters,
        float sampleSpacingMeters,
        byte transitionMask,
        float widthMeters = 0f,
        float depthMeters = 0f,
        bool evaluateProceduralSdfOnGpu = false,
        int widthSamples = 0,
        int heightSamples = 0,
        int depthSamples = 0,
        uint[]? editOverrides = null,
        ulong editContentHash = 0)
    {
        if (sampleCount <= 0 ||
            (samples is null && !evaluateProceduralSdfOnGpu) ||
            (samples is not null && sampleCount > samples.Length))
            throw new ArgumentOutOfRangeException(nameof(sampleCount));
        if (chunkCells is < 4 or > 32 ||
            pointsPerAxis != chunkCells + 3 ||
            sampleCount != pointsPerAxis * pointsPerAxis * pointsPerAxis)
            throw new ArgumentOutOfRangeException(nameof(chunkCells));
        if (materialFlags is not null && sampleCount > materialFlags.Length)
            throw new ArgumentOutOfRangeException(nameof(materialFlags));
        if (editOverrides is not null && checked(sampleCount * 3) > editOverrides.Length)
            throw new ArgumentOutOfRangeException(nameof(editOverrides));

        _samples = samples;
        _materialFlags = materialFlags;
        _editOverrides = editOverrides;
        SampleCount = sampleCount;
        ChunkCells = chunkCells;
        PointsPerAxis = pointsPerAxis;
        Node = node;
        SourceVersion = sourceVersion;
        MinVoxelX = minVoxelX;
        MinVoxelY = minVoxelY;
        MinVoxelZ = minVoxelZ;
        LodStep = lodStep;
        OriginMeters = originMeters;
        SampleSpacingMeters = sampleSpacingMeters;
        WidthMeters = widthMeters;
        DepthMeters = depthMeters;
        EvaluateProceduralSdfOnGpu = evaluateProceduralSdfOnGpu;
        WidthSamples = widthSamples;
        HeightSamples = heightSamples;
        DepthSamples = depthSamples;
        TransitionMask = transitionMask;

        if (evaluateProceduralSdfOnGpu)
        {
            // The density payload is generated on the GPU. An optional validation
            // capture keeps the CPU reference only for active-cell/triangle totals.
            if (samples is not null)
            {
                var cpuCounts = CountActiveCells(samples, chunkCells, pointsPerAxis);
                ActiveCellCount = cpuCounts.ActiveCells;
                RequiredTriangleCount = cpuCounts.Triangles;
                HasCpuCountReference = true;
            }
            else
            {
                ActiveCellCount = 0;
                RequiredTriangleCount = 0;
                HasCpuCountReference = false;
            }

            GeometryHash = CalculateGeometryHash(
                samples ?? Array.Empty<float>(),
                materialFlags ?? Array.Empty<uint>(),
                sampleCount,
                chunkCells, node, minVoxelX, minVoxelY, minVoxelZ,
                lodStep, originMeters, sampleSpacingMeters,
                widthMeters, depthMeters, true,
                widthSamples, heightSamples, depthSamples, transitionMask,
                evaluateProceduralSdfOnGpu ? editContentHash : 0UL);
        }
        else if (materialFlags is null)
        {
            ActiveCellCount = 0;
            RequiredTriangleCount = 0;
            GeometryHash = 0;
        }
        else
        {
            var cellCounts = CountActiveCells(samples!, chunkCells, pointsPerAxis);
            ActiveCellCount = cellCounts.ActiveCells;
            RequiredTriangleCount = cellCounts.Triangles;
            GeometryHash = CalculateGeometryHash(
                samples!, materialFlags, sampleCount,
                chunkCells, node, minVoxelX, minVoxelY, minVoxelZ,
                lodStep, originMeters, sampleSpacingMeters,
                widthMeters, depthMeters, false,
                widthSamples, heightSamples, depthSamples, transitionMask,
                evaluateProceduralSdfOnGpu ? editContentHash : 0UL);
        }

        BoundsMin = originMeters + new Vector3(minVoxelX, minVoxelY, minVoxelZ) * sampleSpacingMeters;
        BoundsMax = BoundsMin + new Vector3(
            chunkCells * lodStep,
            chunkCells * lodStep,
            chunkCells * lodStep) * sampleSpacingMeters;
    }

    private static (int ActiveCells, int Triangles) CountActiveCells(
        float[] samples,
        int cells,
        int points)
    {
        int active = 0;
        int triangles = 0;
        int row = points;
        int slice = points * points;
        for (int z = 0; z < cells; z++)
        for (int y = 0; y < cells; y++)
        {
            int baseIndex = (z + 1) * slice + (y + 1) * row + 1;
            for (int x = 0; x < cells; x++)
            {
                int index = baseIndex + x;
                int code = 0;
                for (int corner = 0; corner < 8; corner++)
                {
                    int sampleIndex = index +
                        (corner & 1) +
                        (((corner >> 1) & 1) * row) +
                        (((corner >> 2) & 1) * slice);
                    if (samples[sampleIndex] < 0f)
                        code |= 1 << corner;
                }

                if (code is not 0 and not 255)
                {
                    active++;
                    int cellClass = TransvoxelDataTables.regularCellClass[code];
                    triangles += TransvoxelDataTables.regularCellData[cellClass].GetTriangleCount();
                }
            }
        }

        return (active, triangles);
    }

    private static ulong CalculateGeometryHash(
        float[] samples,
        uint[] materialFlags,
        int count,
        int cells,
        TerrainLodNodeKey node,
        int minX,
        int minY,
        int minZ,
        int step,
        Vector3 origin,
        float spacing,
        float widthMeters,
        float depthMeters,
        bool evaluateProceduralSdfOnGpu,
        int widthSamples,
        int heightSamples,
        int depthSamples,
        byte transitionMask,
        ulong editContentHash)
    {
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong hash = offset;

        static ulong Mix(ulong value, uint word) =>
            unchecked((value ^ word) * 1099511628211UL);

        hash = Mix(hash, (uint)cells);
        hash = Mix(hash, (uint)node.Lod);
        hash = Mix(hash, (uint)node.X);
        hash = Mix(hash, (uint)node.Y);
        hash = Mix(hash, (uint)node.Z);
        hash = Mix(hash, (uint)minX);
        hash = Mix(hash, (uint)minY);
        hash = Mix(hash, (uint)minZ);
        hash = Mix(hash, (uint)step);
        hash = Mix(hash, BitConverter.SingleToUInt32Bits(origin.X));
        hash = Mix(hash, BitConverter.SingleToUInt32Bits(origin.Y));
        hash = Mix(hash, BitConverter.SingleToUInt32Bits(origin.Z));
        hash = Mix(hash, BitConverter.SingleToUInt32Bits(spacing));
        hash = Mix(hash, BitConverter.SingleToUInt32Bits(widthMeters));
        hash = Mix(hash, BitConverter.SingleToUInt32Bits(depthMeters));
        hash = Mix(hash, evaluateProceduralSdfOnGpu ? 1u : 0u);
        hash = Mix(hash, (uint)widthSamples);
        hash = Mix(hash, (uint)heightSamples);
        hash = Mix(hash, (uint)depthSamples);
        hash = Mix(hash, transitionMask);
        hash = Mix(hash, (uint)editContentHash);
        hash = Mix(hash, (uint)(editContentHash >> 32));

        if (evaluateProceduralSdfOnGpu)
        {
            hash = Mix(hash, TerrainGpuProceduralSdfShader.Revision);
        }
        else
        {
            for (int i = 0; i < count; i++)
            {
                hash = Mix(hash, BitConverter.SingleToUInt32Bits(samples[i]));
                hash = Mix(hash, materialFlags[i]);
            }
        }

        return hash == 0 ? prime : hash;
    }

    public void Dispose()
    {
        float[]? samples = Interlocked.Exchange(ref _samples, null);
        if (samples is not null)
            ArrayPool<float>.Shared.Return(samples, clearArray: false);

        uint[]? materialFlags = Interlocked.Exchange(ref _materialFlags, null);
        if (materialFlags is not null)
            ArrayPool<uint>.Shared.Return(materialFlags, clearArray: false);

        uint[]? editOverrides = Interlocked.Exchange(ref _editOverrides, null);
        if (editOverrides is not null)
            ArrayPool<uint>.Shared.Return(editOverrides, clearArray: false);
    }
}
