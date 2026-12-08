using System.Numerics;
using System.Threading;

namespace RimClone.Engine.Terrain;

/// <summary>
/// Authoritative terrain source. The untouched world is evaluated procedurally;
/// only edited 16^3 bricks are stored. Published brick dictionaries are immutable,
/// so meshing workers can safely retain a snapshot while the game thread edits.
/// </summary>
internal sealed class TerrainSourceField
{
    private Dictionary<TerrainBrickCoord, TerrainEditBrick> _bricks = new();
    private long _version;

    public int WidthSamples { get; }
    public int HeightSamples { get; }
    public int DepthSamples { get; }
    public int WidthCells => WidthSamples - 1;
    public int HeightCells => HeightSamples - 1;
    public int DepthCells => DepthSamples - 1;
    public Vector3 OriginMeters { get; }
    public long Version => Interlocked.Read(ref _version);

    public TerrainSourceField(
        int widthSamples,
        int heightSamples,
        int depthSamples,
        Vector3 originMeters)
    {
        if (widthSamples < 2 || heightSamples < 2 || depthSamples < 2)
            throw new ArgumentOutOfRangeException(nameof(widthSamples));

        WidthSamples = widthSamples;
        HeightSamples = heightSamples;
        DepthSamples = depthSamples;
        OriginMeters = originMeters;
    }

    public TerrainSourceSnapshot CaptureSnapshot() =>
        new(
            WidthSamples,
            HeightSamples,
            DepthSamples,
            OriginMeters,
            Version,
            Volatile.Read(ref _bricks));

    /// <summary>
    /// Subtracts a sphere from the signed field. Positive values are solid,
    /// negative values are air. One immutable brick copy is made per touched
    /// storage brick, not per changed sample.
    /// </summary>
    public TerrainSampleBounds CarveSphere(Vector3 centerMeters, float radiusMeters)
    {
        if (!float.IsFinite(radiusMeters) || radiusMeters <= 0f)
            throw new ArgumentOutOfRangeException(nameof(radiusMeters));

        TerrainSourceSnapshot snapshot = CaptureSnapshot();
        Dictionary<TerrainBrickCoord, TerrainEditBrick> current =
            Volatile.Read(ref _bricks);
        Dictionary<TerrainBrickCoord, TerrainEditBrick> next = new(current);
        Dictionary<TerrainBrickCoord, TerrainEditBrick.Builder> builders = new();

        Vector3 relative = (centerMeters - OriginMeters) / TerrainGrid.SampleSpacingMeters;
        int minX = Math.Clamp((int)MathF.Floor(relative.X - radiusMeters / TerrainGrid.SampleSpacingMeters), 0, WidthSamples - 1);
        int minY = Math.Clamp((int)MathF.Floor(relative.Y - radiusMeters / TerrainGrid.SampleSpacingMeters), 0, HeightSamples - 1);
        int minZ = Math.Clamp((int)MathF.Floor(relative.Z - radiusMeters / TerrainGrid.SampleSpacingMeters), 0, DepthSamples - 1);
        int maxX = Math.Clamp((int)MathF.Ceiling(relative.X + radiusMeters / TerrainGrid.SampleSpacingMeters), 0, WidthSamples - 1);
        int maxY = Math.Clamp((int)MathF.Ceiling(relative.Y + radiusMeters / TerrainGrid.SampleSpacingMeters), 0, HeightSamples - 1);
        int maxZ = Math.Clamp((int)MathF.Ceiling(relative.Z + radiusMeters / TerrainGrid.SampleSpacingMeters), 0, DepthSamples - 1);

        float radiusSquared = radiusMeters * radiusMeters;
        int changedMinX = int.MaxValue;
        int changedMinY = int.MaxValue;
        int changedMinZ = int.MaxValue;
        int changedMaxX = int.MinValue;
        int changedMaxY = int.MinValue;
        int changedMaxZ = int.MinValue;

        for (int z = minZ; z <= maxZ; z++)
        for (int y = minY; y <= maxY; y++)
        for (int x = minX; x <= maxX; x++)
        {
            Vector3 samplePosition = OriginMeters + new Vector3(x, y, z) * TerrainGrid.SampleSpacingMeters;
            Vector3 delta = samplePosition - centerMeters;
            float distanceSquared = delta.LengthSquared();
            if (distanceSquared > radiusSquared)
                continue;

            float currentDensity = snapshot.GetDensity(x, y, z);
            float carvedDensity = MathF.Min(currentDensity, MathF.Sqrt(distanceSquared) - radiusMeters);
            if (MathF.Abs(carvedDensity - currentDensity) < 1e-5f)
                continue;

            TerrainBrickCoord key = new(
                x / TerrainGrid.StorageBrickSize,
                y / TerrainGrid.StorageBrickSize,
                z / TerrainGrid.StorageBrickSize);

            if (!builders.TryGetValue(key, out TerrainEditBrick.Builder? builder))
            {
                current.TryGetValue(key, out TerrainEditBrick? oldBrick);
                builder = new TerrainEditBrick.Builder(oldBrick);
                builders.Add(key, builder);
            }

            int localIndex = TerrainEditBrick.GetLocalIndex(x, y, z);
            builder.SetDensity(localIndex, carvedDensity);

            changedMinX = Math.Min(changedMinX, x);
            changedMinY = Math.Min(changedMinY, y);
            changedMinZ = Math.Min(changedMinZ, z);
            changedMaxX = Math.Max(changedMaxX, x);
            changedMaxY = Math.Max(changedMaxY, y);
            changedMaxZ = Math.Max(changedMaxZ, z);
        }

        if (builders.Count == 0)
            return TerrainSampleBounds.Empty;

        foreach ((TerrainBrickCoord key, TerrainEditBrick.Builder builder) in builders)
            next[key] = builder.Build();

        Volatile.Write(ref _bricks, next);
        Interlocked.Increment(ref _version);

        return new TerrainSampleBounds(
            changedMinX, changedMinY, changedMinZ,
            changedMaxX, changedMaxY, changedMaxZ);
    }

    /// <summary>
    /// Repaints solid samples inside a spherical brush. Density is untouched;
    /// the edit brick stores only material overrides for touched samples.
    /// </summary>
    public TerrainSampleBounds PaintSphere(Vector3 centerMeters, float radiusMeters, ushort materialId)
    {
        if (!float.IsFinite(radiusMeters) || radiusMeters <= 0f)
            throw new ArgumentOutOfRangeException(nameof(radiusMeters));
        if (materialId == 0)
            throw new ArgumentOutOfRangeException(nameof(materialId));

        TerrainSourceSnapshot snapshot = CaptureSnapshot();
        Dictionary<TerrainBrickCoord, TerrainEditBrick> current =
            Volatile.Read(ref _bricks);
        Dictionary<TerrainBrickCoord, TerrainEditBrick> next = new(current);
        Dictionary<TerrainBrickCoord, TerrainEditBrick.Builder> builders = new();

        Vector3 relative = (centerMeters - OriginMeters) / TerrainGrid.SampleSpacingMeters;
        int minX = Math.Clamp((int)MathF.Floor(relative.X - radiusMeters / TerrainGrid.SampleSpacingMeters), 0, WidthSamples - 1);
        int minY = Math.Clamp((int)MathF.Floor(relative.Y - radiusMeters / TerrainGrid.SampleSpacingMeters), 0, HeightSamples - 1);
        int minZ = Math.Clamp((int)MathF.Floor(relative.Z - radiusMeters / TerrainGrid.SampleSpacingMeters), 0, DepthSamples - 1);
        int maxX = Math.Clamp((int)MathF.Ceiling(relative.X + radiusMeters / TerrainGrid.SampleSpacingMeters), 0, WidthSamples - 1);
        int maxY = Math.Clamp((int)MathF.Ceiling(relative.Y + radiusMeters / TerrainGrid.SampleSpacingMeters), 0, HeightSamples - 1);
        int maxZ = Math.Clamp((int)MathF.Ceiling(relative.Z + radiusMeters / TerrainGrid.SampleSpacingMeters), 0, DepthSamples - 1);

        float radiusSquared = radiusMeters * radiusMeters;
        int changedMinX = int.MaxValue;
        int changedMinY = int.MaxValue;
        int changedMinZ = int.MaxValue;
        int changedMaxX = int.MinValue;
        int changedMaxY = int.MinValue;
        int changedMaxZ = int.MinValue;

        for (int z = minZ; z <= maxZ; z++)
        for (int y = minY; y <= maxY; y++)
        for (int x = minX; x <= maxX; x++)
        {
            Vector3 samplePosition = OriginMeters + new Vector3(x, y, z) * TerrainGrid.SampleSpacingMeters;
            if (Vector3.DistanceSquared(samplePosition, centerMeters) > radiusSquared)
                continue;

            if (snapshot.GetDensity(x, y, z) <= 0f ||
                snapshot.GetMaterialId(x, y, z) == materialId)
                continue;

            TerrainBrickCoord key = new(
                x / TerrainGrid.StorageBrickSize,
                y / TerrainGrid.StorageBrickSize,
                z / TerrainGrid.StorageBrickSize);

            if (!builders.TryGetValue(key, out TerrainEditBrick.Builder? builder))
            {
                current.TryGetValue(key, out TerrainEditBrick? oldBrick);
                builder = new TerrainEditBrick.Builder(oldBrick);
                builders.Add(key, builder);
            }

            builder.SetMaterial(TerrainEditBrick.GetLocalIndex(x, y, z), materialId);

            changedMinX = Math.Min(changedMinX, x);
            changedMinY = Math.Min(changedMinY, y);
            changedMinZ = Math.Min(changedMinZ, z);
            changedMaxX = Math.Max(changedMaxX, x);
            changedMaxY = Math.Max(changedMaxY, y);
            changedMaxZ = Math.Max(changedMaxZ, z);
        }

        if (builders.Count == 0)
            return TerrainSampleBounds.Empty;

        foreach ((TerrainBrickCoord key, TerrainEditBrick.Builder builder) in builders)
            next[key] = builder.Build();

        Volatile.Write(ref _bricks, next);
        Interlocked.Increment(ref _version);

        return new TerrainSampleBounds(
            changedMinX, changedMinY, changedMinZ,
            changedMaxX, changedMaxY, changedMaxZ);
    }
}

internal readonly record struct TerrainBrickCoord(int X, int Y, int Z);

internal sealed class TerrainEditBrick
{
    private const int SampleCount =
        TerrainGrid.StorageBrickSize *
        TerrainGrid.StorageBrickSize *
        TerrainGrid.StorageBrickSize;

    private const int MaskWordCount = SampleCount / 64;

    private readonly short[] _density;
    private readonly ushort[] _materials;
    private readonly ulong[] _densityMask;
    private readonly ulong[] _materialMask;

    private TerrainEditBrick(
        short[] density,
        ushort[] materials,
        ulong[] densityMask,
        ulong[] materialMask)
    {
        _density = density;
        _materials = materials;
        _densityMask = densityMask;
        _materialMask = materialMask;
    }

    public bool TryGetDensity(int index, out float value)
    {
        ulong bit = 1UL << (index & 63);
        if ((_densityMask[index >> 6] & bit) == 0)
        {
            value = 0f;
            return false;
        }

        value = _density[index] / TerrainGrid.DensityQuantization;
        return true;
    }

    public bool TryGetMaterial(int index, out ushort value)
    {
        ulong bit = 1UL << (index & 63);
        if ((_materialMask[index >> 6] & bit) == 0)
        {
            value = 0;
            return false;
        }

        value = _materials[index];
        return true;
    }

    public static int GetLocalIndex(int x, int y, int z) =>
        (x & 15) + (y & 15) * 16 + (z & 15) * 256;

    internal sealed class Builder
    {
        private readonly short[] _density;
        private readonly ushort[] _materials;
        private readonly ulong[] _densityMask;
        private readonly ulong[] _materialMask;

        public Builder(TerrainEditBrick? source)
        {
            _density = source is null ? new short[SampleCount] : (short[])source._density.Clone();
            _materials = source is null ? new ushort[SampleCount] : (ushort[])source._materials.Clone();
            _densityMask = source is null ? new ulong[MaskWordCount] : (ulong[])source._densityMask.Clone();
            _materialMask = source is null ? new ulong[MaskWordCount] : (ulong[])source._materialMask.Clone();
        }

        public void SetDensity(int index, float value)
        {
            _density[index] = (short)Math.Clamp(
                (int)MathF.Round(value * TerrainGrid.DensityQuantization),
                short.MinValue,
                short.MaxValue);
            _densityMask[index >> 6] |= 1UL << (index & 63);
        }

        public void SetMaterial(int index, ushort value)
        {
            _materials[index] = value;
            _materialMask[index >> 6] |= 1UL << (index & 63);
        }

        public TerrainEditBrick Build() =>
            new(_density, _materials, _densityMask, _materialMask);
    }
}

/// <summary>
/// Immutable view of the authoritative source at one revision.
/// </summary>
internal sealed class TerrainSourceSnapshot
{
    private readonly Dictionary<TerrainBrickCoord, TerrainEditBrick> _bricks;

    public int WidthSamples { get; }
    public int HeightSamples { get; }
    public int DepthSamples { get; }
    public int WidthCells => WidthSamples - 1;
    public int HeightCells => HeightSamples - 1;
    public int DepthCells => DepthSamples - 1;
    public Vector3 OriginMeters { get; }
    public long Version { get; }

    public TerrainSourceSnapshot(
        int widthSamples,
        int heightSamples,
        int depthSamples,
        Vector3 originMeters,
        long version,
        Dictionary<TerrainBrickCoord, TerrainEditBrick> bricks)
    {
        WidthSamples = widthSamples;
        HeightSamples = heightSamples;
        DepthSamples = depthSamples;
        OriginMeters = originMeters;
        Version = version;
        _bricks = bricks;
    }

    public float GetDensity(int x, int y, int z)
    {
        if ((uint)x >= (uint)WidthSamples || (uint)z >= (uint)DepthSamples)
            return -1f;

        if (y < 0)
            return 8f;

        if (y >= HeightSamples)
            return -1f;

        TerrainBrickCoord key = new(
            x / TerrainGrid.StorageBrickSize,
            y / TerrainGrid.StorageBrickSize,
            z / TerrainGrid.StorageBrickSize);

        if (_bricks.TryGetValue(key, out TerrainEditBrick? brick) &&
            brick.TryGetDensity(TerrainEditBrick.GetLocalIndex(x, y, z), out float editedDensity))
            return editedDensity;

        return TerrainBaseSampler.GetDensity(
            x, y, z, OriginMeters);
    }

    public ushort GetMaterialId(int x, int y, int z)
    {
        if ((uint)x >= (uint)WidthSamples || (uint)z >= (uint)DepthSamples)
            return 0;

        if (y < 0)
            return 1;

        if (y >= HeightSamples || GetDensity(x, y, z) <= 0f)
            return 0;

        TerrainBrickCoord key = new(
            x / TerrainGrid.StorageBrickSize,
            y / TerrainGrid.StorageBrickSize,
            z / TerrainGrid.StorageBrickSize);

        if (_bricks.TryGetValue(key, out TerrainEditBrick? brick) &&
            brick.TryGetMaterial(TerrainEditBrick.GetLocalIndex(x, y, z), out ushort editedMaterial))
            return editedMaterial;

        return TerrainBaseSampler.GetMaterialId(x, y, z, OriginMeters);
    }
}

internal static class TerrainBaseSampler
{
    public static float GetDensity(int x, int y, int z, Vector3 originMeters)
    {
        Vector3 p = originMeters +
            new Vector3(x, y, z) * TerrainGrid.SampleSpacingMeters;

        float height =
            1.25f +
            MathF.Sin(p.X * 0.34f) * 0.25f +
            MathF.Cos(p.Z * 0.29f) * 0.20f +
            MathF.Sin((p.X + p.Z) * 0.19f) * 0.12f;

        float density = height - p.Y;

        // A real horizontal tunnel, subtracted from the base field.
        float tunnelZ = -1.15f + MathF.Sin(p.X * 0.12f) * 0.12f;
        float tunnelDistance = MathF.Sqrt(
            (p.Y - 0.16f) * (p.Y - 0.16f) +
            (p.Z - tunnelZ) * (p.Z - tunnelZ));
        float tunnelInterior = 0.52f - tunnelDistance;
        density = MathF.Min(density, -tunnelInterior);

        // Three implicit boxes form a bridge with a free opening below its lintel.
        float leftSupport = BoxInterior(
            p,
            new Vector3(-1.65f, 2.05f, 1.15f),
            new Vector3(0.30f, 1.05f, 0.46f));
        float rightSupport = BoxInterior(
            p,
            new Vector3(1.65f, 2.05f, 1.15f),
            new Vector3(0.30f, 1.05f, 0.46f));
        float lintel = BoxInterior(
            p,
            new Vector3(0f, 3.12f, 1.15f),
            new Vector3(1.95f, 0.34f, 0.46f));

        density = MathF.Max(density, MathF.Max(leftSupport, MathF.Max(rightSupport, lintel)));
        return density;
    }

    public static ushort GetMaterialId(int x, int y, int z, Vector3 originMeters)
    {
        Vector3 p = originMeters +
            new Vector3(x, y, z) * TerrainGrid.SampleSpacingMeters;

        float surfaceHeight =
            1.25f +
            MathF.Sin(p.X * 0.34f) * 0.25f +
            MathF.Cos(p.Z * 0.29f) * 0.20f +
            MathF.Sin((p.X + p.Z) * 0.19f) * 0.12f;

        if (MathF.Abs(p.X - 3.0f) < 0.55f &&
            MathF.Abs(p.Y - 0.20f) < 0.28f &&
            MathF.Abs(p.Z - 0.10f) < 0.50f)
            return 3;

        return surfaceHeight - p.Y < 0.42f ? (ushort)2 : (ushort)1;
    }

    private static float BoxInterior(Vector3 point, Vector3 center, Vector3 halfExtents)
    {
        Vector3 q = halfExtents - Vector3.Abs(point - center);
        return MathF.Min(q.X, MathF.Min(q.Y, q.Z));
    }
}
