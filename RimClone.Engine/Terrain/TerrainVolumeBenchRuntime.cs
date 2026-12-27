using System.Diagnostics;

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
        BuildTask = Task.Run(() =>
        {
            long started = Stopwatch.GetTimestamp();
            TerrainVolumeBenchTile[] pages = TerrainVolumeBenchSnapshot.SelectPages(world);
            TerrainLodSelectionSnapshot source = world.CaptureLodSelectionSnapshot();
            Volatile.Write(
                ref _status,
                $"Sampling {pages.Length:N0} 8^3 pages from source revision {source.Version}");

            TerrainVolumeBenchSnapshot snapshot = TerrainVolumeBenchSnapshot.Build(source, pages);
            snapshot.WriteNanoVdbInput(InputPath);
            double elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            Volatile.Write(
                ref _status,
                $"Sparse snapshot ready: {snapshot.Tiles.Length:N0} pages, " +
                $"{snapshot.CpuPayloadBytes / (1024d * 1024d):0.0} MiB, " +
                $"{elapsedMs:0} ms. {DescribeConverter()}");
            return snapshot;
        });
    }

    public void StartNanoConverter()
    {
        if (_converterStarted || !BuildTask.IsCompletedSuccessfully)
            return;

        ConverterPath = FindNanoConverter();
        if (ConverterPath is null)
        {
            Volatile.Write(
                ref _status,
                "Sparse backend ready. Build tools/nanovdb-terrain-builder to enable NanoVDB.");
            return;
        }

        _converterStarted = true;
        string executable = ConverterPath;
        string input = InputPath;
        string output = NanoGridPath;
        NanoConverterTask = Task.Run(async () =>
        {
            Volatile.Write(ref _status, "Building NanoVDB tree from the shared terrain snapshot");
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

            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);

            string outputText = (await stdout.ConfigureAwait(false)).Trim();
            string errorText = (await stderr.ConfigureAwait(false)).Trim();
            if (process.ExitCode != 0)
            {
                Volatile.Write(
                    ref _status,
                    $"NanoVDB conversion failed ({process.ExitCode}): {errorText}");
            }
            else
            {
                Volatile.Write(
                    ref _status,
                    string.IsNullOrWhiteSpace(outputText)
                        ? "NanoVDB raw grid generated"
                        : outputText);
            }

            return process.ExitCode;
        });
    }

    public void MarkNanoVdbLoaded() =>
        Volatile.Write(ref _status, "Both backends ready: Sparse Brick Pool and NanoVDB");

    public bool TryGetNanoGrid(out string path)
    {
        path = NanoGridPath;
        return NanoConverterTask is { IsCompletedSuccessfully: true } task &&
               task.Result == 0 &&
               File.Exists(NanoGridPath);
    }

    private static string DescribeConverter() =>
        FindNanoConverter() is null
            ? "NanoVDB converter not built"
            : "NanoVDB converter found";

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
