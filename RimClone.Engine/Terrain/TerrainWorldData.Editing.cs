using System.Diagnostics;
using System.Threading;
using System.Numerics;

using RimClone.Engine.Diagnostics;

namespace RimClone.Engine.Terrain;

internal sealed partial class TerrainWorldData
{
    internal TerrainSampleBounds GetBrushSampleBounds(in TerrainBrushStroke stroke)
    {
        ValidateBrush(stroke);
        GetBrushBounds(stroke.Center, stroke.RadiusMeters,
            out int minX, out int minY, out int minZ,
            out int maxX, out int maxY, out int maxZ);
        return new TerrainSampleBounds(minX, minY, minZ, maxX, maxY, maxZ);
    }

    internal TerrainWorldData CreateEditFork()
    {
        var fork = new TerrainWorldData(
            WidthSamples, HeightSamples, DepthSamples, OriginMeters);

        // The fork stores only edited blocks. Reads fall through to this
        // immutable base world, avoiding a full dictionary copy per brush stroke.
        fork._editForkBase = this;
        Interlocked.Exchange(ref fork._version, Version);
        return fork;
    }

    internal bool TryCommitEditFork(
        TerrainWorldData fork,
        in TerrainSampleBounds changedBounds,
        long expectedVersion,
        out long committedVersion)
    {
        ArgumentNullException.ThrowIfNull(fork);
        committedVersion = Version;
        if (Version != expectedVersion)
            return false;
        if (changedBounds.IsEmpty)
            return true;

        if (fork.WidthSamples != WidthSamples ||
            fork.HeightSamples != HeightSamples ||
            fork.DepthSamples != DepthSamples ||
            fork.OriginMeters != OriginMeters)
            throw new ArgumentException("Edit fork belongs to another terrain world.", nameof(fork));

        int minBlockX = Math.Max(0, changedBounds.MinX) / TerrainGrid.StorageBlockSize;
        int minBlockY = Math.Max(0, changedBounds.MinY) / TerrainGrid.StorageBlockSize;
        int minBlockZ = Math.Max(0, changedBounds.MinZ) / TerrainGrid.StorageBlockSize;
        int maxBlockX = Math.Min(WidthSamples - 1, changedBounds.MaxX) / TerrainGrid.StorageBlockSize;
        int maxBlockY = Math.Min(HeightSamples - 1, changedBounds.MaxY) / TerrainGrid.StorageBlockSize;
        int maxBlockZ = Math.Min(DepthSamples - 1, changedBounds.MaxZ) / TerrainGrid.StorageBlockSize;

        for (int z = minBlockZ; z <= maxBlockZ; z++)
        for (int y = minBlockY; y <= maxBlockY; y++)
        for (int x = minBlockX; x <= maxBlockX; x++)
        {
            var coordinate = new TerrainStorageCoord(x, y, z);
            if (!fork._blocks.TryGetValue(coordinate, out TerrainStorageBlock? changed))
                continue;
            if (_blocks.TryGetValue(coordinate, out TerrainStorageBlock? current) &&
                ReferenceEquals(current, changed))
                continue;

            SetBlock(coordinate, changed);
        }

        Interlocked.Exchange(ref _version, fork.Version);
        committedVersion = Version;
        return true;
    }

    internal TerrainSampleBounds ApplyDensityBrush<T>(
        in TerrainBrushStroke stroke,
        in T operation)
        where T : struct, ITerrainDensityOperation
    {
        long brushApplyStarted = TerrainDiagnostics.BeginStage();
        long started = Stopwatch.GetTimestamp();
        ValidateBrush(stroke);
        GetBrushBounds(stroke.Center, stroke.RadiusMeters,
            out int minX, out int minY, out int minZ,
            out int maxX, out int maxY, out int maxZ);

        float radiusSquared = stroke.RadiusMeters * stroke.RadiusMeters;
        int scannedSamples = 0, insideSamples = 0, changedSamples = 0;
        int changedMinX = int.MaxValue, changedMinY = int.MaxValue, changedMinZ = int.MaxValue;
        int changedMaxX = int.MinValue, changedMaxY = int.MinValue, changedMaxZ = int.MinValue;
        var builders = new Dictionary<TerrainStorageCoord, TerrainStorageBlock.Builder>();

        for (int z = minZ; z <= maxZ; z++)
        for (int y = minY; y <= maxY; y++)
        for (int x = minX; x <= maxX; x++)
        {
            scannedSamples++;
            Vector3 position = OriginMeters +
                new Vector3(x, y, z) * TerrainGrid.SampleSpacingMeters;
            float distanceSquared = Vector3.DistanceSquared(position, stroke.Center);
            if (distanceSquared > radiusSquared)
                continue;

            insideSamples++;
            float distance = MathF.Sqrt(distanceSquared);
            float t = distance / stroke.RadiusMeters;
            float inverse = 1f - t;
            float falloff = inverse * inverse * (1f + 2f * t);

            float current = GetDensity(x, y, z);
            float modified = operation.Apply(
                this, x, y, z, position, current, distance, falloff, stroke);
            short encoded = QuantizeDensity(modified);
            if (encoded == QuantizeDensity(current))
                continue;

            TerrainStorageCoord key = GetStorageCoord(x, y, z);
            if (!builders.TryGetValue(key, out TerrainStorageBlock.Builder? builder))
            {
                TryGetBlock(key, out TerrainStorageBlock? oldBlock);
                builder = new TerrainStorageBlock.Builder(this, key, oldBlock);
                builders.Add(key, builder);
            }

            builder.SetDensity(TerrainStorageBlock.GetLocalIndex(x, y, z), encoded);
            changedSamples++;
            changedMinX = Math.Min(changedMinX, x);
            changedMinY = Math.Min(changedMinY, y);
            changedMinZ = Math.Min(changedMinZ, z);
            changedMaxX = Math.Max(changedMaxX, x);
            changedMaxY = Math.Max(changedMaxY, y);
            changedMaxZ = Math.Max(changedMaxZ, z);
        }

        if (builders.Count == 0)
        {
            TerrainDiagnostics.World(
                $"density-edit operation={typeof(T).Name} center={stroke.Center} radius={stroke.RadiusMeters:0.###}m " +
                $"scanned={scannedSamples} inside={insideSamples} changed=0 blocks=0 " +
                $"elapsed={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}ms");
            TerrainDiagnostics.RecordStage(
                TerrainProfileStage.BrushApply,
                brushApplyStarted);
            return TerrainSampleBounds.Empty;
        }

        long revision = Interlocked.Increment(ref _version);
        foreach ((TerrainStorageCoord key, TerrainStorageBlock.Builder builder) in builders)
            SetBlock(key, builder.Build(revision));

        TerrainSampleBounds result = new(
            changedMinX, changedMinY, changedMinZ,
            changedMaxX, changedMaxY, changedMaxZ);

        TerrainDiagnostics.World(
            $"density-edit operation={typeof(T).Name} center={stroke.Center} radius={stroke.RadiusMeters:0.###}m " +
            $"strength={stroke.Strength:0.###} scanned={scannedSamples} inside={insideSamples} " +
            $"changed={changedSamples} blocks={builders.Count} version={revision} bounds={result} " +
            $"elapsed={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}ms");
        TerrainDiagnostics.RecordStage(
            TerrainProfileStage.BrushApply,
            brushApplyStarted);
        return result;
    }

    internal TerrainSampleBounds PaintMaterialSphere(
        Vector3 centerMeters,
        float radiusMeters,
        ushort materialId)
    {
        if (materialId == 0)
            throw new ArgumentOutOfRangeException(nameof(materialId));

        var stroke = new TerrainBrushStroke(centerMeters, radiusMeters, 1f, materialId);
        ValidateBrush(stroke);

        long brushApplyStarted = TerrainDiagnostics.BeginStage();
        long started = Stopwatch.GetTimestamp();
        const float propagationBandMeters = TerrainVolumeBenchSnapshot.DistanceBandMeters;
        float propagationRadiusMeters = radiusMeters + propagationBandMeters;
        GetBrushBounds(centerMeters, propagationRadiusMeters,
            out int minX, out int minY, out int minZ,
            out int maxX, out int maxY, out int maxZ);

        float coreRadiusSquared = radiusMeters * radiusMeters;
        float propagationRadiusSquared = propagationRadiusMeters * propagationRadiusMeters;
        int scannedSamples = 0, changedSamples = 0;
        int coreChangedSamples = 0, q8BandChangedSamples = 0;
        int changedMinX = int.MaxValue, changedMinY = int.MaxValue, changedMinZ = int.MaxValue;
        int changedMaxX = int.MinValue, changedMaxY = int.MinValue, changedMaxZ = int.MinValue;
        var builders = new Dictionary<TerrainStorageCoord, TerrainStorageBlock.Builder>();

        for (int z = minZ; z <= maxZ; z++)
        for (int y = minY; y <= maxY; y++)
        for (int x = minX; x <= maxX; x++)
        {
            scannedSamples++;
            Vector3 position = OriginMeters +
                new Vector3(x, y, z) * TerrainGrid.SampleSpacingMeters;
            float distanceSquared = Vector3.DistanceSquared(position, centerMeters);
            if (distanceSquared > propagationRadiusSquared)
                continue;

            float density = GetDensity(x, y, z);
            bool coreSolidSample = distanceSquared <= coreRadiusSquared && density > 0f;
            bool q8SurfaceBandSample = MathF.Abs(density) <= propagationBandMeters;
            if (!coreSolidSample && !q8SurfaceBandSample)
                continue;

            if (GetMaterialId(x, y, z) == materialId)
                continue;

            TerrainStorageCoord key = GetStorageCoord(x, y, z);
            if (!builders.TryGetValue(key, out TerrainStorageBlock.Builder? builder))
            {
                TryGetBlock(key, out TerrainStorageBlock? oldBlock);
                builder = new TerrainStorageBlock.Builder(this, key, oldBlock);
                builders.Add(key, builder);
            }

            builder.SetMaterial(TerrainStorageBlock.GetLocalIndex(x, y, z), materialId);
            changedSamples++;
            if (coreSolidSample)
                coreChangedSamples++;
            else
                q8BandChangedSamples++;

            changedMinX = Math.Min(changedMinX, x);
            changedMinY = Math.Min(changedMinY, y);
            changedMinZ = Math.Min(changedMinZ, z);
            changedMaxX = Math.Max(changedMaxX, x);
            changedMaxY = Math.Max(changedMaxY, y);
            changedMaxZ = Math.Max(changedMaxZ, z);
        }

        if (builders.Count == 0)
        {
            TerrainDiagnostics.World(
                $"material-edit material={materialId} center={centerMeters} radius={radiusMeters:0.###}m " +
                $"propagationRadius={propagationRadiusMeters:0.###}m q8Band=±{propagationBandMeters:0.###}m " +
                $"scanned={scannedSamples} changed=0 coreChanged=0 q8BandChanged=0 blocks=0 " +
                $"elapsed={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}ms");
            TerrainDiagnostics.RecordStage(
                TerrainProfileStage.BrushApply,
                brushApplyStarted);
            return TerrainSampleBounds.Empty;
        }

        long revision = Interlocked.Increment(ref _version);
        foreach ((TerrainStorageCoord key, TerrainStorageBlock.Builder builder) in builders)
            SetBlock(key, builder.Build(revision));

        TerrainSampleBounds result = new(
            changedMinX, changedMinY, changedMinZ,
            changedMaxX, changedMaxY, changedMaxZ);

        TerrainDiagnostics.World(
            $"material-edit material={materialId} center={centerMeters} radius={radiusMeters:0.###}m " +
            $"propagationRadius={propagationRadiusMeters:0.###}m q8Band=±{propagationBandMeters:0.###}m " +
            $"scanned={scannedSamples} changed={changedSamples} coreChanged={coreChangedSamples} " +
            $"q8BandChanged={q8BandChangedSamples} blocks={builders.Count} " +
            $"version={revision} bounds={result} elapsed={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}ms");
        TerrainDiagnostics.RecordStage(
            TerrainProfileStage.BrushApply,
            brushApplyStarted);
        return result;
    }

    private static void ValidateBrush(in TerrainBrushStroke stroke)
    {
        if (!float.IsFinite(stroke.Center.X) ||
            !float.IsFinite(stroke.Center.Y) ||
            !float.IsFinite(stroke.Center.Z))
            throw new ArgumentOutOfRangeException(nameof(stroke));

        if (!float.IsFinite(stroke.RadiusMeters) ||
            stroke.RadiusMeters < TerrainGrid.SampleSpacingMeters * 0.5f ||
            stroke.RadiusMeters > 6f)
            throw new ArgumentOutOfRangeException(nameof(stroke.RadiusMeters));

        if (!float.IsFinite(stroke.Strength) || stroke.Strength < 0f)
            throw new ArgumentOutOfRangeException(nameof(stroke.Strength));
    }
}
