using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Threading.Channels;

using RimClone.Engine.Terrain;

namespace RimClone.Engine.Diagnostics;

internal enum TerrainProfileStage
{
    SnapshotCapture,
    SdfSampling,
    SurfaceExtraction,
    WorkerBuild,
    MeshOptimization,
    WorkerQueueWait,
    BrushApply,
    PreviewDeformation,
    GpuBufferUpload,
    TerrainCommandRecord,
    FrameFenceWait,
    RetiredBufferDrain,
    PreviewQueueDrain,
    Count
}

/// <summary>
/// Bounded per-run diagnostics. Detailed events are lossy under pressure;
/// performance aggregates and the final summary remain compact.
/// </summary>
internal static class TerrainDiagnostics
{
    private const int QueueCapacity = 2048;
    private const int MaxMessageChars = 1600;
    private const long EventFileLimit = 256 * 1024;
    private const long SampleFileLimit = 512 * 1024;
    private const int RotatedFiles = 2;
    private const double AnomalyCooldownSeconds = 5d;
    private const long MemoryGrowthWarningBytes = 256L * 1024 * 1024;

    private static readonly double[] HistogramLimits =
        [4d, 8d, 12d, 16d, 20d, 33d, 50d, 100d, 250d, double.PositiveInfinity];

    private readonly record struct Entry(
        DateTimeOffset Timestamp,
        long Sequence,
        string Category,
        string Message,
        bool IsSample);

    private readonly record struct VolumeRenderProfileKey(
        int Width,
        int Height,
        string PresentMode,
        bool VSync,
        bool AiVision,
        float Noise,
        float Grid,
        float Contour,
        float Fov,
        int DiagnosticMode,
        bool SliceEnabled,
        float SliceHeight,
        int TerrainR,
        int TerrainG,
        int TerrainB,
        int BackgroundR,
        int BackgroundG,
        int BackgroundB);

    private static readonly double MillisecondsPerStopwatchTick = 1000d / Stopwatch.Frequency;
    private static readonly int[] _frameHistogram = new int[HistogramLimits.Length];
    private static readonly int[] _mainUpdateHistogram = new int[HistogramLimits.Length];
    private static readonly int[] _selectorHistogram = new int[HistogramLimits.Length];
    private static readonly int[] _uploadHistogram = new int[HistogramLimits.Length];

    private static readonly long[] _stageTicks = new long[(int)TerrainProfileStage.Count];
    private static readonly long[] _stageMaxTicks = new long[(int)TerrainProfileStage.Count];
    private static readonly long[] _stageCalls = new long[(int)TerrainProfileStage.Count];
    private static readonly long[] _stageBytes = new long[(int)TerrainProfileStage.Count];

    private static Process? _process;
    private static long _lastResourceSampleTimestamp;
    private static long _lastProcessCpuTicks;
    private static long _lastAllocatedBytes;
    private static int _lastGc0;
    private static int _lastGc1;
    private static int _lastGc2;
    private static int _gc0Delta;
    private static int _gc1Delta;
    private static int _gc2Delta;
    private static double _processCpuPercent;
    private static double _processCpuCores;
    private static double _allocatedMiBPerSecond;
    private static double _privateBytesMiB;
    private static double _gcHeapMiB;
    private static double _gcFragmentedMiB;
    private static double _peakProcessCpuPercent;
    private static double _peakAllocatedMiBPerSecond;
    private static long _peakPrivateBytes;

    private static Channel<Entry>? _channel;
    private static FileStream? _checkpointStream;
    private static long _checkpointOffset;
    private static Task? _writerTask;
    private static string? _directory;
    private static long _sequence;
    private static long _queued;
    private static long _queuePeak;
    private static long _droppedEvents;
    private static long _droppedSamples;
    private static long _writtenEvents;
    private static long _writtenSamples;
    private static long _anomalyCount;

    // Frame timing and snapshots are sampled on the main/render thread. No locks are needed.
    private static long _startedTimestamp;
    private static long _lastSampleTimestamp;
    private static DateTimeOffset _startedUtc;
    private static long _lastSelectorRunCount;
    private static long _lastWorkingSetBytes;
    private static long _initialWorkingSetBytes;
    private static long _peakWorkingSetBytes;
    private static long _initialManagedBytes;
    private static long _peakManagedBytes;
    private static long _pendingWorkingSetBytes;
    private static long _pendingManagedBytes;
    private static double _lastFrameIntervalMs;
    private static double _lastMainUpdateMs;
    private static double _lastSelectorMs;
    private static double _lastUploadMs;
    private static long _lastSlowFrameWarning;
    private static long _lastMainUpdateWarning;
    private static long _lastSelectorWarning;
    private static long _lastUploadWarning;
    private static long _lastQueueWarning;
    private static long _lastMemoryWarning;

    private static bool _benchFrameWindowActive;
    private static TerrainVolumeBenchMode _benchFrameBackend;
    private static long _benchFrameStarted;
    private static long _benchFrameCount;
    private static double _benchFrameIntervalSum;
    private static double _benchFrameIntervalMax;
    private static double _benchRenderCpuSum;
    private static double _benchRenderCpuMax;

    private static long _frameCount;
    private static long _frameIntervalCount;
    private static long _firstRenderedFrameTimestamp;
    private static long _lastRenderedFrameTimestamp;
    private static long _lastRecordedFrameId;
    private static long _duplicateFrameRecords;
    private static double _frameSum;
    private static double _frameMax;
    private static long _mainUpdateCount;
    private static double _mainUpdateSum;
    private static double _mainUpdateMax;
    private static long _selectorCount;
    private static double _selectorSum;
    private static double _selectorMax;
    private static long _uploadCount;
    private static double _uploadSum;
    private static double _uploadMax;

    private static bool _volumeProfileInitialized;
    private static VolumeRenderProfileKey _lastVolumeProfileKey;
    private static int _volumeProfileFrameCounter;
    private static long _lastTerrainGpuBudgetWarning;

    /// <summary>Starts a low-overhead stage timer. Zero means diagnostics are disabled.</summary>
    public static long BeginStage() =>
        Volatile.Read(ref _channel) is null ? 0L : Stopwatch.GetTimestamp();

    /// <summary>
    /// Records into fixed atomic counters only. No strings, locks or disk I/O are
    /// performed on the measured worker/render thread.
    /// </summary>
    public static void RecordStage(
        TerrainProfileStage stage,
        long startedTimestamp,
        long transferredBytes = 0)
    {
        if (startedTimestamp == 0 || Volatile.Read(ref _channel) is null)
            return;

        int index = (int)stage;
        if ((uint)index >= (uint)TerrainProfileStage.Count)
            return;

        long elapsed = Stopwatch.GetTimestamp() - startedTimestamp;
        if (elapsed < 0)
            return;

        Interlocked.Add(ref _stageTicks[index], elapsed);
        Interlocked.Increment(ref _stageCalls[index]);
        if (transferredBytes > 0)
            Interlocked.Add(ref _stageBytes[index], transferredBytes);
        UpdatePeak(ref _stageMaxTicks[index], elapsed);
    }

    private static void AppendStageSample(StringBuilder row, TerrainProfileStage stage)
    {
        int index = (int)stage;
        long ticks = Interlocked.Exchange(ref _stageTicks[index], 0);
        long maxTicks = Interlocked.Exchange(ref _stageMaxTicks[index], 0);
        long calls = Interlocked.Exchange(ref _stageCalls[index], 0);
        long bytes = Interlocked.Exchange(ref _stageBytes[index], 0);
        row.Append(',').Append((ticks * MillisecondsPerStopwatchTick).ToString("0.###", CultureInfo.InvariantCulture));
        row.Append(',').Append((maxTicks * MillisecondsPerStopwatchTick).ToString("0.###", CultureInfo.InvariantCulture));
        row.Append(',').Append(calls.ToString(CultureInfo.InvariantCulture));
        row.Append(',').Append((bytes / 1048576d).ToString("0.###", CultureInfo.InvariantCulture));
    }

    private static void CaptureRuntimeResources()
    {
        Process? process = _process;
        if (process is null)
            return;

        long now = Stopwatch.GetTimestamp();
        long elapsedTicks = now - _lastResourceSampleTimestamp;
        if (elapsedTicks <= 0)
            return;

        process.Refresh();
        long cpuTicks = process.TotalProcessorTime.Ticks;
        long allocatedBytes = GC.GetTotalAllocatedBytes(precise: false);
        GCMemoryInfo gc = GC.GetGCMemoryInfo();

        double elapsedSeconds = elapsedTicks / (double)Stopwatch.Frequency;
        double cpuSeconds = Math.Max(0L, cpuTicks - _lastProcessCpuTicks) /
                            (double)TimeSpan.TicksPerSecond;
        long allocatedDelta = Math.Max(0L, allocatedBytes - _lastAllocatedBytes);

        _processCpuCores = cpuSeconds / elapsedSeconds;
        _processCpuPercent = _processCpuCores * 100d / Math.Max(1, Environment.ProcessorCount);
        _allocatedMiBPerSecond = allocatedDelta / 1048576d / elapsedSeconds;
        _privateBytesMiB = process.PrivateMemorySize64 / 1048576d;
        _gcHeapMiB = gc.HeapSizeBytes / 1048576d;
        _gcFragmentedMiB = gc.FragmentedBytes / 1048576d;

        _peakProcessCpuPercent = Math.Max(_peakProcessCpuPercent, _processCpuPercent);
        _peakAllocatedMiBPerSecond = Math.Max(_peakAllocatedMiBPerSecond, _allocatedMiBPerSecond);
        _peakPrivateBytes = Math.Max(_peakPrivateBytes, process.PrivateMemorySize64);

        _lastResourceSampleTimestamp = now;
        _lastProcessCpuTicks = cpuTicks;
        _lastAllocatedBytes = allocatedBytes;
        int gc0 = GC.CollectionCount(0);
        int gc1 = GC.CollectionCount(1);
        int gc2 = GC.CollectionCount(2);
        _gc0Delta = Math.Max(0, gc0 - _lastGc0);
        _gc1Delta = Math.Max(0, gc1 - _lastGc1);
        _gc2Delta = Math.Max(0, gc2 - _lastGc2);
        _lastGc0 = gc0;
        _lastGc1 = gc1;
        _lastGc2 = gc2;
    }

    public static string Start()
    {
        if (_channel is not null)
            return _directory!;

        string workingDirectory = Environment.CurrentDirectory;
        string projectDirectory = Directory.Exists(Path.Combine(workingDirectory, "RimClone.Engine"))
            ? Path.Combine(workingDirectory, "RimClone.Engine")
            : workingDirectory;

        _directory = Path.Combine(
            projectDirectory,
            "logs",
            $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Environment.ProcessId}");
        Directory.CreateDirectory(_directory);

        try
        {
            _checkpointStream = new FileStream(
                Path.Combine(_directory, "checkpoints.log"),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.Read,
                1024,
                FileOptions.None);
            _checkpointOffset = _checkpointStream.Length;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Diagnostic checkpoint file unavailable: {exception.Message}");
        }

        ResetRunStatistics();
        _startedUtc = DateTimeOffset.UtcNow;
        _startedTimestamp = Stopwatch.GetTimestamp();
        _lastSampleTimestamp = _startedTimestamp;
        _initialWorkingSetBytes = Environment.WorkingSet;
        _peakWorkingSetBytes = _initialWorkingSetBytes;
        _lastWorkingSetBytes = _initialWorkingSetBytes;
        _initialManagedBytes = GC.GetTotalMemory(false);
        _peakManagedBytes = _initialManagedBytes;
        _process = Process.GetCurrentProcess();
        _process.Refresh();
        _lastProcessCpuTicks = _process.TotalProcessorTime.Ticks;
        _lastAllocatedBytes = GC.GetTotalAllocatedBytes(precise: false);
        _lastGc0 = GC.CollectionCount(0);
        _lastGc1 = GC.CollectionCount(1);
        _lastGc2 = GC.CollectionCount(2);
        _lastResourceSampleTimestamp = _startedTimestamp;

        Channel<Entry> channel = Channel.CreateBounded<Entry>(
            new BoundedChannelOptions(QueueCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
                AllowSynchronousContinuations = false
            });

        Volatile.Write(ref _channel, channel);
        _writerTask = Task.Run(() => WriteLoopAsync(channel.Reader));

        Engine($"RUN_START pid={Environment.ProcessId} queueCapacity={QueueCapacity} " +
               $"eventFileLimit={EventFileLimit} sampleFileLimit={SampleFileLimit}");
        return _directory;
    }

    public static void Engine(string message) => Write("ENGINE", message);
    public static void Editor(string message) => Write("EDITOR", message);
    public static void Raycast(string message) => Write("RAYCAST", message);
    public static void World(string message) => Write("WORLD", message);
    public static void Meshing(string message) => Write("MESH", message);
    public static void Gpu(string message) => Write("GPU", message);
    public static void Bench(string message) => Write("BENCH", message);
    public static void SparsePagesAllocated(
        int newlyAllocated,
        int totalAllocated,
        int capacity,
        bool resizedBuffers) =>
        Bench(
            $"SPARSE_PAGES_ALLOCATED newlyAllocated={newlyAllocated} totalAllocated={totalAllocated} " +
            $"capacity={capacity} resizedBuffers={resizedBuffers.ToString().ToLowerInvariant()}");
    public static void Camera(string message) => Write("CAMERA", message);
    public static void Probe(string message) => Write("PROBE", message);
    public static void Sim(string message) => Write("SIM", message);

    /// <summary>
    /// Aggregates benchmark frame timings on the render thread and emits one
    /// compact event per backend window. No per-frame strings or disk I/O.
    /// </summary>
    public static void RecordBenchFrame(
        TerrainVolumeBenchMode backend,
        double frameIntervalMs,
        double renderCpuMs)
    {
        if (Volatile.Read(ref _channel) is null)
            return;

        long now = Stopwatch.GetTimestamp();
        if (_benchFrameWindowActive && _benchFrameBackend != backend)
            FlushBenchFrameWindow(now);

        if (!_benchFrameWindowActive)
        {
            _benchFrameWindowActive = true;
            _benchFrameBackend = backend;
            _benchFrameStarted = now;
            _benchFrameCount = 0;
            _benchFrameIntervalSum = 0d;
            _benchFrameIntervalMax = 0d;
            _benchRenderCpuSum = 0d;
            _benchRenderCpuMax = 0d;
        }

        frameIntervalMs = Math.Max(0d, frameIntervalMs);
        renderCpuMs = Math.Max(0d, renderCpuMs);
        _benchFrameCount++;
        _benchFrameIntervalSum += frameIntervalMs;
        _benchFrameIntervalMax = Math.Max(_benchFrameIntervalMax, frameIntervalMs);
        _benchRenderCpuSum += renderCpuMs;
        _benchRenderCpuMax = Math.Max(_benchRenderCpuMax, renderCpuMs);

        if (now - _benchFrameStarted >= Stopwatch.Frequency)
            FlushBenchFrameWindow(now);
    }

    private static void FlushBenchFrameWindow(long now)
    {
        if (!_benchFrameWindowActive || _benchFrameCount == 0)
        {
            _benchFrameWindowActive = false;
            return;
        }

        double elapsedMs = Math.Max(0d, (now - _benchFrameStarted) * MillisecondsPerStopwatchTick);
        double averageFrameMs = _benchFrameIntervalSum / _benchFrameCount;
        string backendName = _benchFrameBackend.ToString();
        Bench(
            $"FRAME_WINDOW backend={backendName} samples={_benchFrameCount} " +
            $"elapsedMs={elapsedMs:0.###} avgFrameIntervalMs={averageFrameMs:0.###} " +
            $"fps={(averageFrameMs > 0d ? 1000d / averageFrameMs : 0d):0.###} " +
            $"maxFrameIntervalMs={_benchFrameIntervalMax:0.###} " +
            $"avgRenderCpuMs={_benchRenderCpuSum / _benchFrameCount:0.###} " +
            $"maxRenderCpuMs={_benchRenderCpuMax:0.###}");

        _benchFrameWindowActive = false;
        _benchFrameCount = 0;
        _benchFrameIntervalSum = 0d;
        _benchFrameIntervalMax = 0d;
        _benchRenderCpuSum = 0d;
        _benchRenderCpuMax = 0d;
    }

    /// <summary>
    /// Counts every successfully rendered frame independently from the optional
    /// benchmark subsystem. This is the source for summary.txt frame/FPS/p95.
    /// </summary>
    public static void RecordFrame(long frameId)
    {
        if (frameId <= 0 || Volatile.Read(ref _channel) is null)
            return;

        long previousFrameId = Volatile.Read(ref _lastRecordedFrameId);
        while (true)
        {
            if (frameId <= previousFrameId)
            {
                Interlocked.Increment(ref _duplicateFrameRecords);
                return;
            }

            long observedFrameId = Interlocked.CompareExchange(
                ref _lastRecordedFrameId,
                frameId,
                previousFrameId);
            if (observedFrameId == previousFrameId)
                break;

            previousFrameId = observedFrameId;
        }

        // This call is made only after RenderFrame returns (submit + present),
        // so the interval measures completed render frames rather than loop ticks.
        long now = Stopwatch.GetTimestamp();
        if (_frameCount == 0)
            _firstRenderedFrameTimestamp = now;
        else
        {
            double intervalMs =
                (now - _lastRenderedFrameTimestamp) * MillisecondsPerStopwatchTick;
            if (double.IsFinite(intervalMs) && intervalMs > 0d)
            {
                _frameIntervalCount++;
                _frameSum += intervalMs;
                _frameMax = Math.Max(_frameMax, intervalMs);
                _lastFrameIntervalMs = intervalMs;
                AddHistogram(_frameHistogram, intervalMs);
            }
        }

        _lastRenderedFrameTimestamp = now;
        _frameCount++;

        if (now - _lastSampleTimestamp >= Stopwatch.Frequency)
        {
            _lastSampleTimestamp = now;
            CaptureRuntimeResources();
        }
    }

    /// <summary>
    /// Emits a compact render profile when settings change and every 120 frames.
    /// This method is called on the render thread; formatting and event enqueueing
    /// happen only when a profile or budget warning is due.
    /// </summary>
    public static void RecordVolumeRenderProfile(
        int width,
        int height,
        string presentMode,
        bool vsync,
        bool aiVision,
        float noise,
        float grid,
        float contour,
        Vector3 cameraPosition,
        float cameraHeightAboveSdf,
        float pitch,
        float yaw,
        float fov,
        int diagnosticMode,
        bool sliceEnabled,
        float sliceHeightMeters,
        int terrainR,
        int terrainG,
        int terrainB,
        int backgroundR,
        int backgroundG,
        int backgroundB,
        double terrainGpuMs,
        int maxRaySteps,
        bool airPageDda,
        float farMinStepMaxMeters,
        float farShadingDistanceMeters)
    {
        if (Volatile.Read(ref _channel) is null)
            return;

        var key = new VolumeRenderProfileKey(
            width, height, presentMode, vsync, aiVision,
            noise, grid, contour, fov, diagnosticMode,
            sliceEnabled, sliceHeightMeters,
            terrainR, terrainG, terrainB,
            backgroundR, backgroundG, backgroundB);
        bool settingsChanged = !_volumeProfileInitialized ||
                               key != _lastVolumeProfileKey;
        _volumeProfileFrameCounter++;

        if (settingsChanged || _volumeProfileFrameCounter >= 120)
        {
            string cameraHeight = float.IsFinite(cameraHeightAboveSdf)
                ? cameraHeightAboveSdf.ToString("0.##", CultureInfo.InvariantCulture)
                : "n/a";

            string gpuTime = double.IsFinite(terrainGpuMs)
                ? terrainGpuMs.ToString("0.###", CultureInfo.InvariantCulture)
                : "n/a";
            Gpu(string.Format(
                CultureInfo.InvariantCulture,
                "VOLUME_RENDER_PROFILE resolution={0}x{1} presentMode={2} vsync={3} " +
                "aiVision={4} noise={5:0.###} grid={6:0.###} contour={7:0.###} " +
                "cameraPos={8:0.##},{9:0.##},{10:0.##} cameraHeightAboveSdf={11} " +
                "pitch={12:0.####} yaw={13:0.####} fov={14:0.##} diagnosticMode={15} " +
                "sliceEnabled={16} sliceHeight={17:0.##} terrainColor={18}/{19}/{20} " +
                "background={21}/{22}/{23} terrainGpuMs={24} maxRaySteps={25} " +
                "airPageDda={26} farMinStepMax={27:0.##} farShadingDist={28:0}m",
                width, height, presentMode, vsync ? "true" : "false",
                aiVision ? "true" : "false", noise, grid, contour,
                cameraPosition.X, cameraPosition.Y, cameraPosition.Z, cameraHeight,
                pitch, yaw, fov, diagnosticMode,
                sliceEnabled, sliceHeightMeters,
                terrainR, terrainG, terrainB,
                backgroundR, backgroundG, backgroundB,
                gpuTime, maxRaySteps, airPageDda ? "true" : "false",
                farMinStepMaxMeters, farShadingDistanceMeters));

            _volumeProfileInitialized = true;
            _lastVolumeProfileKey = key;
            _volumeProfileFrameCounter = 0;
        }

        if (double.IsFinite(terrainGpuMs) && terrainGpuMs > 14.0)
        {
            long now = Stopwatch.GetTimestamp();
            if (now - _lastTerrainGpuBudgetWarning >= Stopwatch.Frequency * 5L)
            {
                _lastTerrainGpuBudgetWarning = now;
                string cameraHeight = float.IsFinite(cameraHeightAboveSdf)
                    ? cameraHeightAboveSdf.ToString("0.##", CultureInfo.InvariantCulture)
                    : "n/a";
                Gpu(string.Format(
                    CultureInfo.InvariantCulture,
                    "TERRAIN_GPU_BUDGET_EXCEEDED terrainMs={0:0.###} resolution={1}x{2} " +
                    "aiVision={3} noise={4:0.###} grid={5:0.###} contour={6:0.###} " +
                    "diagnosticMode={7} cameraHeightAboveSdf={8} " +
                    "cameraPos={9:0.##},{10:0.##},{11:0.##} presentMode={12} vsync={13}",
                    terrainGpuMs, width, height,
                    aiVision ? "true" : "false", noise, grid, contour,
                    diagnosticMode, cameraHeight,
                    cameraPosition.X, cameraPosition.Y, cameraPosition.Z,
                    presentMode, vsync ? "true" : "false"));
            }
        }
    }

    /// <summary>
    /// Writes a rare crash-localization checkpoint directly to disk.
    /// Call only at coarse stage boundaries, never from a per-frame hot loop.
    /// </summary>
    public static void Checkpoint(string message)
    {
        FileStream? stream = Volatile.Read(ref _checkpointStream);
        if (stream is null)
            return;

        try
        {
            string line = string.Create(
                CultureInfo.InvariantCulture,
                $"{DateTimeOffset.UtcNow:O} [T{Environment.CurrentManagedThreadId:D2}] {message}{Environment.NewLine}");
            byte[] bytes = Encoding.UTF8.GetBytes(line);
            long end = Interlocked.Add(ref _checkpointOffset, bytes.LongLength);
            RandomAccess.Write(stream.SafeFileHandle, bytes, end - bytes.LongLength);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Diagnostic checkpoint failed: {exception.Message}");
        }
    }

    public static void Shutdown()
    {
        Channel<Entry>? channel = Volatile.Read(ref _channel);
        if (channel is null)
            return;

        FlushBenchFrameWindow(Stopwatch.GetTimestamp());
        Engine("RUN_END");
        channel.Writer.TryComplete();
        _writerTask?.GetAwaiter().GetResult();
        Volatile.Write(ref _channel, null);
        _writerTask = null;

        FileStream? checkpointStream = Interlocked.Exchange(ref _checkpointStream, null);
        if (checkpointStream is not null)
        {
            try
            {
                RandomAccess.FlushToDisk(checkpointStream.SafeFileHandle);
                checkpointStream.Dispose();
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"Diagnostic checkpoint close failed: {exception.Message}");
            }
        }

        _process?.Dispose();
        _process = null;

        try
        {
            File.WriteAllText(
                Path.Combine(_directory!, "summary.txt"),
                BuildSummary(),
                Encoding.UTF8);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Performance summary failed: {exception.Message}");
        }
    }

    private static void ResetRunStatistics()
    {
        Array.Clear(_frameHistogram, 0, _frameHistogram.Length);
        Array.Clear(_mainUpdateHistogram, 0, _mainUpdateHistogram.Length);
        Array.Clear(_selectorHistogram, 0, _selectorHistogram.Length);
        Array.Clear(_uploadHistogram, 0, _uploadHistogram.Length);
        Array.Clear(_stageTicks, 0, _stageTicks.Length);
        Array.Clear(_stageMaxTicks, 0, _stageMaxTicks.Length);
        Array.Clear(_stageCalls, 0, _stageCalls.Length);
        Array.Clear(_stageBytes, 0, _stageBytes.Length);

        _sequence = 0;
        _queued = 0;
        _queuePeak = 0;
        _droppedEvents = 0;
        _droppedSamples = 0;
        _writtenEvents = 0;
        _writtenSamples = 0;
        _anomalyCount = 0;
        _lastSelectorRunCount = 0;
        _lastWorkingSetBytes = 0;
        _initialWorkingSetBytes = 0;
        _peakWorkingSetBytes = 0;
        _initialManagedBytes = 0;
        _peakManagedBytes = 0;
        _gc0Delta = 0;
        _gc1Delta = 0;
        _gc2Delta = 0;
        _processCpuPercent = 0d;
        _processCpuCores = 0d;
        _allocatedMiBPerSecond = 0d;
        _privateBytesMiB = 0d;
        _gcHeapMiB = 0d;
        _gcFragmentedMiB = 0d;
        _peakProcessCpuPercent = 0d;
        _peakAllocatedMiBPerSecond = 0d;
        _peakPrivateBytes = 0;
        _pendingWorkingSetBytes = 0;
        _pendingManagedBytes = 0;
        _lastFrameIntervalMs = 0d;
        _lastMainUpdateMs = 0d;
        _lastSelectorMs = 0d;
        _lastUploadMs = 0d;
        _lastSlowFrameWarning = 0;
        _lastMainUpdateWarning = 0;
        _lastSelectorWarning = 0;
        _lastUploadWarning = 0;
        _lastQueueWarning = 0;
        _lastMemoryWarning = 0;
        _benchFrameWindowActive = false;
        _benchFrameBackend = TerrainVolumeBenchMode.SparseBrick;
        _benchFrameStarted = 0;
        _benchFrameCount = 0;
        _benchFrameIntervalSum = 0d;
        _benchFrameIntervalMax = 0d;
        _benchRenderCpuSum = 0d;
        _benchRenderCpuMax = 0d;
        _frameCount = 0;
        _lastRecordedFrameId = 0;
        _duplicateFrameRecords = 0;
        _frameSum = 0d;
        _frameMax = 0d;
        _mainUpdateCount = 0;
        _mainUpdateSum = 0d;
        _mainUpdateMax = 0d;
        _selectorCount = 0;
        _selectorSum = 0d;
        _selectorMax = 0d;
        _uploadCount = 0;
        _uploadSum = 0d;
        _uploadMax = 0d;
        _volumeProfileInitialized = false;
        _lastVolumeProfileKey = default;
        _volumeProfileFrameCounter = 0;
        _lastTerrainGpuBudgetWarning = 0;
    }

    private static void Write(string category, string message)
    {
        Channel<Entry>? channel = Volatile.Read(ref _channel);
        if (channel is null)
            return;

        if (message.Length > MaxMessageChars)
            message = message[..MaxMessageChars] + "…";

        Enqueue(channel, new Entry(
            DateTimeOffset.UtcNow,
            Interlocked.Increment(ref _sequence),
            category,
            message,
            IsSample: false));
    }

    private static void EnqueueSample(string row)
    {
        Channel<Entry>? channel = Volatile.Read(ref _channel);
        if (channel is null)
            return;

        Enqueue(channel, new Entry(
            DateTimeOffset.UtcNow,
            Interlocked.Increment(ref _sequence),
            "PERF",
            row,
            IsSample: true));
    }

    private static void Enqueue(Channel<Entry> channel, in Entry entry)
    {
        long queued = Interlocked.Increment(ref _queued);
        UpdatePeak(ref _queuePeak, queued);
        if (channel.Writer.TryWrite(entry))
            return;

        Interlocked.Decrement(ref _queued);
        if (entry.IsSample)
            Interlocked.Increment(ref _droppedSamples);
        else
            Interlocked.Increment(ref _droppedEvents);
    }

    private static void UpdatePeak(ref long target, long value)
    {
        long current;
        while (value > (current = Interlocked.Read(ref target)) &&
               Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    private static async Task WriteLoopAsync(ChannelReader<Entry> reader)
    {
        string eventPath = Path.Combine(_directory!, "events.log");
        string samplePath = Path.Combine(_directory!, "performance.csv");
        StreamWriter? eventWriter = null;
        StreamWriter? sampleWriter = null;
        long eventBytes = 0;
        long sampleBytes = 0;

        try
        {
            await foreach (Entry entry in reader.ReadAllAsync().ConfigureAwait(false))
            {
                Interlocked.Decrement(ref _queued);
                if (entry.IsSample)
                {
                    if (sampleWriter is null)
                    {
                        sampleBytes = GetFileLength(samplePath);
                        sampleWriter = OpenWriter(samplePath);
                        if (sampleBytes == 0)
                        {
                            await sampleWriter.WriteLineAsync(CsvHeader).ConfigureAwait(false);
                            sampleBytes = Encoding.UTF8.GetByteCount(CsvHeader) + 1;
                        }
                    }

                    int rowBytes = Encoding.UTF8.GetByteCount(entry.Message) + 1;
                    if (sampleBytes + rowBytes > SampleFileLimit)
                    {
                        await sampleWriter.FlushAsync().ConfigureAwait(false);
                        await sampleWriter.DisposeAsync().ConfigureAwait(false);
                        sampleWriter = null;
                        RotateFiles(samplePath);
                        sampleBytes = 0;
                        sampleWriter = OpenWriter(samplePath);
                        await sampleWriter.WriteLineAsync(CsvHeader).ConfigureAwait(false);
                        sampleBytes = Encoding.UTF8.GetByteCount(CsvHeader) + 1;
                    }

                    await sampleWriter.WriteLineAsync(entry.Message).ConfigureAwait(false);
                    sampleBytes += rowBytes;
                    await sampleWriter.FlushAsync().ConfigureAwait(false);
                    if (eventWriter is not null)
                        await eventWriter.FlushAsync().ConfigureAwait(false);
                    Interlocked.Increment(ref _writtenSamples);
                    continue;
                }

                string line = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{entry.Timestamp:O} [{entry.Sequence:D8}] [{entry.Category}] {entry.Message}");
                int lineBytes = Encoding.UTF8.GetByteCount(line) + 1;
                if (eventWriter is null)
                {
                    eventBytes = GetFileLength(eventPath);
                    eventWriter = OpenWriter(eventPath);
                }

                if (eventBytes + lineBytes > EventFileLimit)
                {
                    await eventWriter.FlushAsync().ConfigureAwait(false);
                    await eventWriter.DisposeAsync().ConfigureAwait(false);
                    eventWriter = null;
                    RotateFiles(eventPath);
                    eventBytes = 0;
                    eventWriter = OpenWriter(eventPath);
                }

                await eventWriter.WriteLineAsync(line).ConfigureAwait(false);
                eventBytes += lineBytes;
                Interlocked.Increment(ref _writtenEvents);
            }
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Diagnostics writer failed: {exception}");
        }
        finally
        {
            if (eventWriter is not null)
            {
                try
                {
                    await eventWriter.FlushAsync().ConfigureAwait(false);
                    await eventWriter.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine($"Event log flush failed: {exception.Message}");
                }
            }

            if (sampleWriter is not null)
            {
                try
                {
                    await sampleWriter.FlushAsync().ConfigureAwait(false);
                    await sampleWriter.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine($"Performance CSV flush failed: {exception.Message}");
                }
            }
        }
    }

    private static StreamWriter OpenWriter(string path) =>
        new(new FileStream(
            path,
            FileMode.Append,
            FileAccess.Write,
            FileShare.Read,
            16 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan));

    private static long GetFileLength(string path) =>
        File.Exists(path) ? new FileInfo(path).Length : 0L;

    private static void RotateFiles(string path)
    {
        string oldest = path + "." + RotatedFiles;
        if (File.Exists(oldest))
            File.Delete(oldest);

        for (int index = RotatedFiles - 1; index >= 1; index--)
        {
            string source = path + "." + index;
            string destination = path + "." + (index + 1);
            if (File.Exists(source))
                File.Move(source, destination);
        }

        if (File.Exists(path))
            File.Move(path, path + ".1");
    }

    private static void AddHistogram(int[] histogram, double value)
    {
        for (int i = 0; i < HistogramLimits.Length; i++)
        {
            if (value > HistogramLimits[i])
                continue;

            histogram[i]++;
            return;
        }

        histogram[^1]++;
    }

    private static string Percentile95(int[] histogram, long count)
    {
        if (count == 0)
            return "n/a";

        long target = (long)Math.Ceiling(count * 0.95d);
        long accumulated = 0;
        for (int i = 0; i < histogram.Length; i++)
        {
            accumulated += histogram[i];
            if (accumulated < target)
                continue;

            return double.IsPositiveInfinity(HistogramLimits[i])
                ? ">250"
                : HistogramLimits[i].ToString("0.###", CultureInfo.InvariantCulture);
        }

        return ">250";
    }

    private static double Average(double sum, long count) =>
        count == 0 ? 0d : sum / count;

    private static void ReportAnomaly(
        string name,
        string details,
        ref long lastWarningTimestamp,
        long now)
    {
        long previous = Interlocked.Read(ref lastWarningTimestamp);
        if (now - previous < Stopwatch.Frequency * AnomalyCooldownSeconds)
            return;
        if (Interlocked.CompareExchange(ref lastWarningTimestamp, now, previous) != previous)
            return;

        Interlocked.Increment(ref _anomalyCount);
        Write("ANOMALY", $"{name} {details}");
    }

    private static string BuildSummary()
    {
        double elapsedSeconds = Stopwatch.GetElapsedTime(_startedTimestamp).TotalSeconds;
        double averageFrameMs = Average(_frameSum, _frameIntervalCount);
        double renderDurationSeconds = _frameCount > 1 && _lastRenderedFrameTimestamp > _firstRenderedFrameTimestamp
            ? (_lastRenderedFrameTimestamp - _firstRenderedFrameTimestamp) / (double)Stopwatch.Frequency
            : 0d;
        double averageFps = renderDurationSeconds > 0d
            ? (_frameCount - 1) / renderDurationSeconds
            : 0d;

        var report = new StringBuilder(2048);
        report.AppendLine("RIMCLONE ENGINE — PERFORMANCE REPORT");
        report.AppendLine($"Started UTC: {_startedUtc:O}");
        report.AppendLine($"Duration: {elapsedSeconds:0.0} s");
        report.AppendLine();
        report.AppendLine("[FRAME]");
        report.AppendLine($"Frames: {_frameCount:N0}");
        report.AppendLine($"Duplicate frame records suppressed: {Interlocked.Read(ref _duplicateFrameRecords):N0}");
        report.AppendLine($"Average FPS: {averageFps:0.0}");
        report.AppendLine($"Rendered-frame interval ms: samples={_frameIntervalCount:N0}, avg={averageFrameMs:0.###}, p95<={Percentile95(_frameHistogram, _frameIntervalCount)}, max={_frameMax:0.###}");
        report.AppendLine();
        report.AppendLine("[LOD MAIN THREAD]");
        report.AppendLine($"Update ms: avg={Average(_mainUpdateSum, _mainUpdateCount):0.###}, p95<={Percentile95(_mainUpdateHistogram, _mainUpdateCount)}, max={_mainUpdateMax:0.###}");
        report.AppendLine();
        report.AppendLine("[LOD BACKGROUND SELECTOR]");
        report.AppendLine($"Completed selections: {_selectorCount:N0}");
        report.AppendLine($"Duration ms: avg={Average(_selectorSum, _selectorCount):0.###}, p95<={Percentile95(_selectorHistogram, _selectorCount)}, max={_selectorMax:0.###}");
        report.AppendLine();
        report.AppendLine("[GPU UPLOAD]");
        report.AppendLine($"Upload batch ms: avg={Average(_uploadSum, _uploadCount):0.###}, p95<={Percentile95(_uploadHistogram, _uploadCount)}, max={_uploadMax:0.###}");
        report.AppendLine();
        report.AppendLine("[DIAGNOSTICS HEALTH]");
        report.AppendLine($"Anomalies: {Interlocked.Read(ref _anomalyCount)}");
        report.AppendLine($"Events written: {Interlocked.Read(ref _writtenEvents)}");
        report.AppendLine($"Events dropped: {Interlocked.Read(ref _droppedEvents)}");
        report.AppendLine($"Performance samples written: {Interlocked.Read(ref _writtenSamples)}");
        report.AppendLine($"Performance samples dropped: {Interlocked.Read(ref _droppedSamples)}");
        report.AppendLine($"Peak queue depth: {Interlocked.Read(ref _queuePeak)} / {QueueCapacity}");
        report.AppendLine($"Queue capacity: {QueueCapacity}");
        report.AppendLine();
        report.AppendLine("[MEMORY]");
        report.AppendLine($"Process working set MiB: start={_initialWorkingSetBytes / 1048576d:0.0}, peak={_peakWorkingSetBytes / 1048576d:0.0}");
        report.AppendLine($"Managed heap MiB: start={_initialManagedBytes / 1048576d:0.0}, peak={_peakManagedBytes / 1048576d:0.0}");
        report.AppendLine($"Process CPU: peak={_peakProcessCpuPercent:0.0}% of all logical cores");
        report.AppendLine($"Allocated managed memory: peak={_peakAllocatedMiBPerSecond:0.0} MiB/s");
        report.AppendLine($"Private bytes: peak={_peakPrivateBytes / 1048576d:0.0} MiB");
        report.AppendLine();
        report.AppendLine("[FILES]");
        report.AppendLine("summary.txt — this report");
        report.AppendLine("performance.csv[.1..2] — one resource/timing row per second");
        report.AppendLine("events.log[.1..2] — significant events and throttled anomalies");
        report.AppendLine("p95 is estimated from fixed latency buckets; maximum and average are exact.");
        return report.ToString();
    }

    private const string CsvHeader =
        "utc,frame_interval_ms,lod_main_update_ms,lod_selector_ms,lod_upload_ms," +
        "lod_roots,lod_leaves,lod_1m,lod_2m,lod_4m,lod_8m,lod_missing_packets," +
        "lod_queue,lod_inflight,lod_desired,lod_workers,storage_blocks,storage_payload_mb," +
        "base_cache_mb,base_cache_hits,base_cache_misses,cpu_chunks,cpu_vertices,cpu_triangles," +
        "cpu_geometry_mb,gpu_chunks,gpu_vertices,gpu_triangles,gpu_vertex_mb,gpu_index_mb," +
        "gpu_wireframe_cpu_index_mb,process_working_set_mb,managed_heap_mb," +
        "lod_capture_regular_backlog,lod_capture_urgent_backlog,lod_capture_retry_backlog," +
        "process_cpu_percent,process_cpu_cores,allocated_mb_s,private_bytes_mb,gc_heap_mb,gc_fragmented_mb," +
        "gc_gen0_delta,gc_gen1_delta,gc_gen2_delta," +
        "snapshot_capture_ms,snapshot_capture_max_ms,snapshot_capture_calls,snapshot_capture_mb," +
        "sdf_sampling_ms,sdf_sampling_max_ms,sdf_sampling_calls,sdf_sampling_mb," +
        "surface_extraction_ms,surface_extraction_max_ms,surface_extraction_calls,surface_extraction_mb," +
        "worker_build_ms,worker_build_max_ms,worker_build_calls,worker_build_mb," +
        "mesh_optimization_ms,mesh_optimization_max_ms,mesh_optimization_calls,mesh_optimization_mb," +
        "worker_queue_wait_ms,worker_queue_wait_max_ms,worker_queue_wait_calls,worker_queue_wait_mb," +
        "brush_apply_ms,brush_apply_max_ms,brush_apply_calls,brush_apply_mb," +
        "preview_deformation_ms,preview_deformation_max_ms,preview_deformation_calls,preview_deformation_mb," +
        "gpu_buffer_upload_ms,gpu_buffer_upload_max_ms,gpu_buffer_upload_calls,gpu_buffer_upload_mb," +
        "terrain_command_record_ms,terrain_command_record_max_ms,terrain_command_record_calls,terrain_command_record_mb," +
        "frame_fence_wait_ms,frame_fence_wait_max_ms,frame_fence_wait_calls,frame_fence_wait_mb," +
        "retired_buffer_drain_ms,retired_buffer_drain_max_ms,retired_buffer_drain_calls,retired_buffer_drain_mb," +
        "preview_queue_drain_ms,preview_queue_drain_max_ms,preview_queue_drain_calls,preview_queue_drain_mb";
}
