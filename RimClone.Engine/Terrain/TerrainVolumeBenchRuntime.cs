using System.Diagnostics;

using RimClone.Engine.Diagnostics;

namespace RimClone.Engine.Terrain;

/// <summary>
/// Builds the immutable CPU page snapshot consumed by Vulkan SparseBrick.
/// Page selection and sampling run off the render thread; GPU resources are
/// created by VulkanTerrainRenderer on the owning render thread.
/// </summary>
internal sealed class TerrainVolumeBenchRuntime
{
    private string _status = "Selecting sparse pages";

    public Task<TerrainVolumeBenchSnapshot> BuildTask { get; }
    public string Status => Volatile.Read(ref _status);

    public TerrainVolumeBenchRuntime(TerrainWorldData world)
    {
        ArgumentNullException.ThrowIfNull(world);
        TerrainDiagnostics.Bench("SPARSE_SNAPSHOT_REQUESTED");

        BuildTask = Task.Run(() =>
        {
            long totalStarted = Stopwatch.GetTimestamp();
            long managedAllocationStart = GC.GetTotalAllocatedBytes(precise: false);
            try
            {
                float sampleSpacing = TerrainVolumeBenchSnapshot.VoxelSizeMeters;
                float nyquistFrequency = 0.5f / sampleSpacing;
                float conservativeFrequency = 0.25f / sampleSpacing;
                float noiseFrequency = TerrainDensitySource.SurfaceDetailNoiseFrequency;
                TerrainDiagnostics.Bench(
                    $"SDF_SOURCE_PROFILE sampleSpacingM={sampleSpacing:0.###} " +
                    $"surfaceNoiseFrequency={noiseFrequency:0.###} " +
                    $"surfaceNoiseAmplitudeM={TerrainDensitySource.SurfaceDetailNoiseAmplitudeMeters:0.###} " +
                    $"surfaceNoiseFadeStartM={TerrainDensitySource.SurfaceDetailNoiseFadeStartMeters:0.###} " +
                    $"surfaceNoiseFadeEndM={TerrainDensitySource.SurfaceDetailNoiseFadeEndMeters:0.###} " +
                    $"nyquistCyclesPerM={nyquistFrequency:0.###} " +
                    $"fourSampleLimitCyclesPerM={conservativeFrequency:0.###} " +
                    $"noiseSamplesPerPeriod={1f / (noiseFrequency * sampleSpacing):0.###} " +
                    $"aliasSafe={noiseFrequency <= conservativeFrequency} " +
                    $"materialField=source-backed-all-inbounds fallbackRadiusSteps=2 " +
                    $"materialPatchHaloM={TerrainVolumeBenchSnapshot.PagePatchHaloSamples * TerrainGrid.SampleSpacingMeters:0.###} " +
                    "interpolation=trilinear normal=central-difference-near,tetrahedral-4tap-after-300m");

                long phaseStarted = Stopwatch.GetTimestamp();
                TerrainVolumePageSelection selection = TerrainVolumeBenchSnapshot.SelectPages(world);
                TerrainVolumeBenchTile[] pages = selection.Tiles;
                double pageSelectionMs = Stopwatch.GetElapsedTime(phaseStarted).TotalMilliseconds;
                TerrainDiagnostics.Bench(
                    $"SPARSE_PAGE_SELECTION_DONE pages={pages.Length:N0} " +
                    $"columns={selection.SolidTopPageY.Length:N0} " +
                    $"pageTable={TerrainVolumeBenchSnapshot.PageCountX}x{TerrainVolumeBenchSnapshot.PageCountY}x{TerrainVolumeBenchSnapshot.PageCountZ} " +
                    $"sampleStride={TerrainVolumeBenchSnapshot.SampleStride} " +
                    $"pageSizeM={TerrainVolumeBenchSnapshot.PageSizeMeters:0.###} " +
                    $"elapsedMs={pageSelectionMs:0.###}");

                phaseStarted = Stopwatch.GetTimestamp();
                TerrainDensitySnapshot source = world.CaptureDensitySnapshot();
                double sourceCaptureMs = Stopwatch.GetElapsedTime(phaseStarted).TotalMilliseconds;
                Volatile.Write(
                    ref _status,
                    $"Sampling {pages.Length:N0} 8^3 pages from source revision {source.Version}");
                TerrainDiagnostics.Bench(
                    $"SPARSE_SOURCE_CAPTURE_DONE sourceVersion={source.Version} " +
                    $"elapsedMs={sourceCaptureMs:0.###}");

                phaseStarted = Stopwatch.GetTimestamp();
                TerrainVolumeBenchSnapshot snapshot = TerrainVolumeBenchSnapshot.Build(source, selection);
                double snapshotBuildMs = Stopwatch.GetElapsedTime(phaseStarted).TotalMilliseconds;
                double totalMs = Stopwatch.GetElapsedTime(totalStarted).TotalMilliseconds;
                long managedAllocatedProcessBytes =
                    GC.GetTotalAllocatedBytes(precise: false) - managedAllocationStart;
                TerrainBaseDensityCacheStatistics baseCache = world.BaseDensityCacheStatistics;
                Volatile.Write(
                    ref _status,
                    $"SparseBrick snapshot ready: {snapshot.Tiles.Length:N0} pages, " +
                    $"{snapshot.CpuPayloadBytes / (1024d * 1024d):0.0} MiB, {totalMs:0} ms.");

                int reservePages = Math.Max(
                    TerrainVolumeBenchSnapshot.InitialPageReserveCount,
                    (int)Math.Ceiling(snapshot.Tiles.Length * 0.10d));
                TerrainDiagnostics.Bench(
                    $"SPARSE_PAGE_RESERVE_REQUESTED allocated={snapshot.Tiles.Length:N0} " +
                    $"reservePages={reservePages:N0} recommendedCapacity={checked(snapshot.Tiles.Length + reservePages):N0}");
                TerrainDiagnostics.Bench(
                    $"SPARSE_SNAPSHOT_READY sourceVersion={snapshot.SourceVersion} pages={snapshot.Tiles.Length:N0} " +
                    $"cpuBytes={snapshot.CpuPayloadBytes:N0} pageSelectionMs={pageSelectionMs:0.###} " +
                    $"sourceCaptureMs={sourceCaptureMs:0.###} snapshotBuildMs={snapshotBuildMs:0.###} " +
                    $"totalMs={totalMs:0.###} managedAllocatedProcessBytes={managedAllocatedProcessBytes:N0} " +
                    $"baseCachePages={baseCache.Pages}/{baseCache.Capacity} " +
                    $"baseCacheMisses={baseCache.Misses} baseCacheEvictions={baseCache.Evictions} " +
                    $"baseCacheSamplesComputed={baseCache.SamplesComputed}");
                return snapshot;
            }
            catch (Exception exception)
            {
                Volatile.Write(ref _status, $"SparseBrick snapshot failed: {exception.GetBaseException().Message}");
                TerrainDiagnostics.Bench(
                    $"SPARSE_SNAPSHOT_FAILED elapsedMs={Stopwatch.GetElapsedTime(totalStarted).TotalMilliseconds:0.###} " +
                    $"error={exception}");
                throw;
            }
        });
    }
}
