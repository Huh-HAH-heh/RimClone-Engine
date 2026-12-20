using System.Buffers;

namespace RimClone.Engine.Terrain;

/// <summary>
/// Transfers ownership of one immutable LOD SDF sample array from the CPU mesher
/// to the optional GPU classification pass. The array remains pooled and is
/// returned only after the corresponding frame-slot fence has completed.
/// </summary>
internal sealed class TerrainGpuSourceSampleBlock : IDisposable
{
    internal static readonly bool CaptureEnabled =
        string.Equals(
            Environment.GetEnvironmentVariable("RIMCLONE_GPU_TERRAIN_CLASSIFY"),
            "1",
            StringComparison.Ordinal);

    private float[]? _samples;

    public int SampleCount { get; }
    public int ChunkCells { get; }
    public int PointsPerAxis { get; }
    public TerrainLodNodeKey Node { get; }
    public long SourceVersion { get; }

    public ReadOnlySpan<float> Samples
    {
        get
        {
            float[] samples = _samples
                ?? throw new ObjectDisposedException(nameof(TerrainGpuSourceSampleBlock));
            return samples.AsSpan(0, SampleCount);
        }
    }

    public TerrainGpuSourceSampleBlock(
        float[] samples,
        int sampleCount,
        int chunkCells,
        int pointsPerAxis,
        TerrainLodNodeKey node,
        long sourceVersion)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (sampleCount <= 0 || sampleCount > samples.Length)
            throw new ArgumentOutOfRangeException(nameof(sampleCount));
        if (chunkCells is < 4 or > 32 ||
            pointsPerAxis != chunkCells + 3 ||
            sampleCount != pointsPerAxis * pointsPerAxis * pointsPerAxis)
            throw new ArgumentOutOfRangeException(nameof(chunkCells));

        _samples = samples;
        SampleCount = sampleCount;
        ChunkCells = chunkCells;
        PointsPerAxis = pointsPerAxis;
        Node = node;
        SourceVersion = sourceVersion;
    }

    public void Dispose()
    {
        float[]? samples = Interlocked.Exchange(ref _samples, null);
        if (samples is not null)
            ArrayPool<float>.Shared.Return(samples, clearArray: false);
    }
}
