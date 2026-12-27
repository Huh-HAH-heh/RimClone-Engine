using System.Diagnostics;

using RimClone.Engine.Diagnostics;

namespace RimClone.Engine.Terrain;

/// <summary>
/// Starts a one-revision benchmark snapshot from the current world. The CPU
/// preparation is intentionally outside the render loop; both GPU backends
/// consume the exact same resulting 8^3 pages.
/// </summary>
internal sealed class TerrainVolumeBenchRuntime
{
    private string _status = "Preparing source page list";
    private bool _converterStarted;
    private bool _converterLookupCompleted;

    public Task<TerrainVolumeBenchSnapshot> BuildTask { get; }
    public Task<int>? NanoConverterTask { get; private set; }
    public string Status => Volatile.Read(ref _status);
    public string InputPath { get; }
    public string NanoGridPath { get; }
    public string? ConverterPath { get; private set; }

    public TerrainVolumeBenchRuntime(TerrainWorldData world)
    {
        ArgumentNullException.ThrowIfNull(world);

        string root = FindRepositoryRoot();
        string dataDirectory = Path.Combine(root, "bench-data");
        Directory.CreateDirectory(dataDirectory);
        InputPath = Path.Combine(dataDirectory, "rimclone-terrain.rclvol");
        NanoGridPath = Path.Combine(dataDirectory, "rimclone-terrain.rawgrid");

        _status = "Selecting sparse pages and capturing the current terrain revision";
        TerrainDiagnostics.Bench(
            $"SNAPSHOT_REQUESTED root={root} input={InputPath} nanoOutput={NanoGridPath}");

        BuildTask = Task.Run(() =>
        {
            long totalStarted = Stopwatch.GetTimestamp();
            try
            {
                float sampleSpacing = TerrainGrid.SampleSpacingMeters;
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
                    "interpolation=trilinear normal=filtered-central-difference");
                long phaseStarted = Stopwatch.GetTimestamp();
                TerrainVolumeBenchTile[] pages = TerrainVolumeBenchSnapshot.SelectPages(world);
                double pageSelectionMs = Stopwatch.GetElapsedTime(phaseStarted).TotalMilliseconds;
                TerrainDiagnostics.Bench(
                    $"SNAPSHOT_PAGE_SELECTION_DONE pages={pages.Length:N0} " +
                    $"elapsedMs={pageSelectionMs:0.###}");

                phaseStarted = Stopwatch.GetTimestamp();
                TerrainLodSelectionSnapshot source = world.CaptureLodSelectionSnapshot();
                double sourceCaptureMs = Stopwatch.GetElapsedTime(phaseStarted).TotalMilliseconds;
                Volatile.Write(
                    ref _status,
                    $"Sampling {pages.Length:N0} 8^3 pages from source revision {source.Version}");
                TerrainDiagnostics.Bench(
                    $"SNAPSHOT_SOURCE_CAPTURE_DONE sourceVersion={source.Version} " +
                    $"elapsedMs={sourceCaptureMs:0.###}");

                phaseStarted = Stopwatch.GetTimestamp();
                TerrainVolumeBenchSnapshot snapshot = TerrainVolumeBenchSnapshot.Build(source, pages);
                double snapshotBuildMs = Stopwatch.GetElapsedTime(phaseStarted).TotalMilliseconds;
                TerrainDiagnostics.Bench(
                    $"SNAPSHOT_SDF_BUILD_DONE sourceVersion={snapshot.SourceVersion} " +
                    $"pages={snapshot.Tiles.Length:N0} pageTableEntries={snapshot.PageTable.Length:N0} " +
                    $"sdfSamples={snapshot.SignedDistanceQ8.Length:N0} " +
                    $"attributeSamples={snapshot.MaterialFlags.Length:N0} " +
                    $"cpuBytes={snapshot.CpuPayloadBytes:N0} elapsedMs={snapshotBuildMs:0.###}");

                phaseStarted = Stopwatch.GetTimestamp();
                snapshot.WriteNanoVdbInput(InputPath);
                double serializationMs = Stopwatch.GetElapsedTime(phaseStarted).TotalMilliseconds;
                long inputBytes = new FileInfo(InputPath).Length;

                ConverterPath = FindNanoConverter();
                _converterLookupCompleted = true;
                string converter = ConverterPath is null ? "not-built" : ConverterPath;
                double totalMs = Stopwatch.GetElapsedTime(totalStarted).TotalMilliseconds;
                Volatile.Write(
                    ref _status,
                    $"Sparse snapshot ready: {snapshot.Tiles.Length:N0} pages, " +
                    $"{snapshot.CpuPayloadBytes / (1024d * 1024d):0.0} MiB, " +
                    $"{totalMs:0} ms. " +
                    (ConverterPath is null ? "NanoVDB converter not built" : "NanoVDB converter found"));

                TerrainDiagnostics.Bench(
                    $"SNAPSHOT_READY sourceVersion={snapshot.SourceVersion} pages={snapshot.Tiles.Length:N0} " +
                    $"cpuBytes={snapshot.CpuPayloadBytes:N0} inputBytes={inputBytes:N0} " +
                    $"pageSelectionMs={pageSelectionMs:0.###} sourceCaptureMs={sourceCaptureMs:0.###} " +
                    $"sdfBuildMs={snapshotBuildMs:0.###} serializationMs={serializationMs:0.###} " +
                    $"totalMs={totalMs:0.###} converter={converter}");
                return snapshot;
            }
            catch (Exception exception)
            {
                Volatile.Write(ref _status, $"Snapshot failed: {exception.GetBaseException().Message}");
                TerrainDiagnostics.Bench(
                    $"SNAPSHOT_FAILED elapsedMs={Stopwatch.GetElapsedTime(totalStarted).TotalMilliseconds:0.###} " +
                    $"error={exception}");
                throw;
            }
        });
    }

    public void StartNanoConverter()
    {
        if (_converterStarted || !BuildTask.IsCompletedSuccessfully)
            return;

        if (!_converterLookupCompleted)
        {
            ConverterPath = FindNanoConverter();
            _converterLookupCompleted = true;
        }

        if (ConverterPath is null)
        {
            _converterStarted = true;
            Volatile.Write(
                ref _status,
                "Sparse backend ready. Build tools/nanovdb-terrain-builder to enable NanoVDB.");
            TerrainDiagnostics.Bench(
                $"NANOVDB_CONVERTER_NOT_FOUND searchedRoot={FindRepositoryRoot()} " +
                "expected=out/nanovdb-terrain-builder/Release/nanovdb-terrain-builder.exe");
            return;
        }

        _converterStarted = true;
        string executable = ConverterPath;
        string input = InputPath;
        string output = NanoGridPath;
        NanoConverterTask = Task.Run(async () =>
        {
            long started = Stopwatch.GetTimestamp();
            try
            {
                Volatile.Write(ref _status, "Building NanoVDB tree from the shared terrain snapshot");
                long inputBytes = File.Exists(input) ? new FileInfo(input).Length : 0L;
                TerrainDiagnostics.Bench(
                    $"NANOVDB_CONVERTER_START exe={executable} inputBytes={inputBytes:N0} " +
                    $"input={input} output={output}");

                var startInfo = new ProcessStartInfo
                {
                    FileName = executable,
                    Arguments = $"\"{input}\" \"{output}\"",
                    WorkingDirectory = Path.GetDirectoryName(executable)!,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                using Process process = Process.Start(startInfo)
                    ?? throw new InvalidOperationException("Could not start the NanoVDB terrain converter.");

                TerrainDiagnostics.Bench($"NANOVDB_CONVERTER_PROCESS_STARTED pid={process.Id}");
                Task<string> stdout = process.StandardOutput.ReadToEndAsync();
                Task<string> stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync().ConfigureAwait(false);
                await Task.WhenAll(stdout, stderr).ConfigureAwait(false);

                string outputText = (await stdout.ConfigureAwait(false)).Trim();
                string errorText = (await stderr.ConfigureAwait(false)).Trim();
                double elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                long outputBytes = File.Exists(output) ? new FileInfo(output).Length : 0L;
                if (process.ExitCode != 0)
                {
                    Volatile.Write(
                        ref _status,
                        $"NanoVDB conversion failed ({process.ExitCode}): {errorText}");
                    TerrainDiagnostics.Bench(
                        $"NANOVDB_CONVERTER_FAILED exitCode={process.ExitCode} elapsedMs={elapsedMs:0.###} " +
                        $"outputBytes={outputBytes:N0} stdout={Clip(outputText)} stderr={Clip(errorText)}");
                }
                else
                {
                    Volatile.Write(
                        ref _status,
                        string.IsNullOrWhiteSpace(outputText)
                            ? "NanoVDB raw grid generated"
                            : outputText);
                    TerrainDiagnostics.Bench(
                        $"NANOVDB_CONVERTER_DONE exitCode=0 elapsedMs={elapsedMs:0.###} " +
                        $"outputBytes={outputBytes:N0} stdout={Clip(outputText)}");
                }

                return process.ExitCode;
            }
            catch (Exception exception)
            {
                Volatile.Write(ref _status, $"NanoVDB converter failed: {exception.GetBaseException().Message}");
                TerrainDiagnostics.Bench(
                    $"NANOVDB_CONVERTER_EXCEPTION elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###} " +
                    $"error={exception}");
                throw;
            }
        });
    }

    public void MarkNanoVdbLoaded()
    {
        Volatile.Write(ref _status, "Both backends ready: Sparse Brick Pool and NanoVDB");
        TerrainDiagnostics.Bench("NANOVDB_BACKEND_READY sharedSnapshot=true");
    }

    public bool TryGetNanoGrid(out string path)
    {
        path = NanoGridPath;
        return NanoConverterTask is { IsCompletedSuccessfully: true } task &&
               task.Result == 0 &&
               File.Exists(NanoGridPath);
    }

    private static string Clip(string value) =>
        value.Length <= 700 ? value : value[..700] + "…";

    private static string? FindNanoConverter()
    {
        string root = FindRepositoryRoot();
        string[] candidates =
        [
            Path.Combine(root, "out", "nanovdb-terrain-builder", "Release", "nanovdb-terrain-builder.exe"),
            Path.Combine(root, "out", "nanovdb-terrain-builder", "nanovdb-terrain-builder.exe"),
            Path.Combine(root, "out", "nanovdb-terrain-builder", "Release", "nanovdb-terrain-builder")
        ];

        foreach (string candidate in candidates)
            if (File.Exists(candidate))
                return candidate;

        return null;
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(Directory.GetCurrentDirectory());
        while (directory is not null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "RimClone.Engine")) &&
                Directory.Exists(Path.Combine(directory.FullName, "tools")))
                return directory.FullName;
            directory = directory.Parent;
        }

        return Directory.GetCurrentDirectory();
    }
}
