using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading.Channels;

using RimClone.Engine.Terrain;

namespace RimClone.Engine.Diagnostics;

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

    private static readonly int[] _frameHistogram = new int[HistogramLimits.Length];
    private static readonly int[] _mainUpdateHistogram = new int[HistogramLimits.Length];
    private static readonly int[] _selectorHistogram = new int[HistogramLimits.Length];
    private static readonly int[] _uploadHistogram = new int[HistogramLimits.Length];

    private static Channel<Entry>? _channel;
    private static readonly object _checkpointGate = new();
    private static FileStream? _checkpointStream;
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

    private static long _frameCount;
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
                FileMode.Append,
                FileAccess.Write,
                FileShare.Read,
                1024,
                FileOptions.WriteThrough);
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
    public static void Camera(string message) => Write("CAMERA", message);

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
            lock (_checkpointGate)
            {
                if (!ReferenceEquals(stream, Volatile.Read(ref _checkpointStream)))
                    return;

                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Diagnostic checkpoint failed: {exception.Message}");
        }
    }

    /// <summary>
    /// Called once per rendered frame. Aggregates timings in fixed histograms and
    /// writes one CSV sample per second. It never waits for disk I/O.
    /// </summary>
    public static bool RecordFrameTiming(
        double frameIntervalMs,
        double mainUpdateMs,
        double selectorMs,
        long selectorRunCount,
        double uploadMs,
        int queuedRequests,
        int inFlight,
        int workerCount,
        int lodLeafCount)
    {
        if (Volatile.Read(ref _channel) is null)
            return false;

        frameIntervalMs = Math.Max(0d, frameIntervalMs);
        mainUpdateMs = Math.Max(0d, mainUpdateMs);
        selectorMs = Math.Max(0d, selectorMs);
        uploadMs = Math.Max(0d, uploadMs);

        _lastFrameIntervalMs = frameIntervalMs;
        _lastMainUpdateMs = mainUpdateMs;
        _lastSelectorMs = selectorMs;
        _lastUploadMs = uploadMs;

        _frameCount++;
        _frameSum += frameIntervalMs;
        _frameMax = Math.Max(_frameMax, frameIntervalMs);
        AddHistogram(_frameHistogram, frameIntervalMs);

        _mainUpdateCount++;
        _mainUpdateSum += mainUpdateMs;
        _mainUpdateMax = Math.Max(_mainUpdateMax, mainUpdateMs);
        AddHistogram(_mainUpdateHistogram, mainUpdateMs);

        _uploadCount++;
        _uploadSum += uploadMs;
        _uploadMax = Math.Max(_uploadMax, uploadMs);
        AddHistogram(_uploadHistogram, uploadMs);

        if (selectorRunCount != _lastSelectorRunCount)
        {
            _lastSelectorRunCount = selectorRunCount;
            _selectorCount++;
            _selectorSum += selectorMs;
            _selectorMax = Math.Max(_selectorMax, selectorMs);
            AddHistogram(_selectorHistogram, selectorMs);
        }

        long now = Stopwatch.GetTimestamp();
        if (frameIntervalMs >= 50d)
            ReportAnomaly("SLOW_FRAME", $"frameInterval={frameIntervalMs:0.###}ms", ref _lastSlowFrameWarning, now);
        if (mainUpdateMs >= 8d)
            ReportAnomaly("SLOW_MAIN_LOD", $"update={mainUpdateMs:0.###}ms leaves={lodLeafCount}", ref _lastMainUpdateWarning, now);
        if (selectorRunCount != 0 && selectorMs >= 100d)
            ReportAnomaly("SLOW_LOD_SELECTOR", $"duration={selectorMs:0.###}ms runs={selectorRunCount}", ref _lastSelectorWarning, now);
        if (uploadMs >= 8d)
            ReportAnomaly("SLOW_GPU_UPLOAD", $"upload={uploadMs:0.###}ms", ref _lastUploadWarning, now);
        if (queuedRequests >= 24)
            ReportAnomaly("LOD_QUEUE_HIGH", $"queued={queuedRequests} inFlight={inFlight} workers={workerCount}", ref _lastQueueWarning, now);

        if (now - _lastSampleTimestamp < Stopwatch.Frequency)
            return false;

        _lastSampleTimestamp = now;
        _pendingWorkingSetBytes = Environment.WorkingSet;
        _pendingManagedBytes = GC.GetTotalMemory(false);
        if (_lastWorkingSetBytes > 0 &&
            _pendingWorkingSetBytes - _lastWorkingSetBytes >= MemoryGrowthWarningBytes)
        {
            ReportAnomaly(
                "MEMORY_JUMP",
                $"workingSetDelta={(_pendingWorkingSetBytes - _lastWorkingSetBytes) / 1048576d:0.0}MiB " +
                $"workingSet={_pendingWorkingSetBytes / 1048576d:0.0}MiB managed={_pendingManagedBytes / 1048576d:0.0}MiB",
                ref _lastMemoryWarning,
                now);
        }
        _lastWorkingSetBytes = _pendingWorkingSetBytes;
        _peakWorkingSetBytes = Math.Max(_peakWorkingSetBytes, _pendingWorkingSetBytes);
        _peakManagedBytes = Math.Max(_peakManagedBytes, _pendingManagedBytes);
        return true;
    }

    /// <summary>
    /// Collects the heavier world/cache/GPU counters only once per second.
    /// </summary>
    public static void RecordSnapshot(
        TerrainLodSelectionStatistics lod,
        int pendingCaptures,
        int queuedRequests,
        int inFlight,
        int desiredNodes,
        int workerCount,
        TerrainStorageStatistics storage,
        TerrainBaseDensityCacheStatistics densityCache,
        TerrainMeshStatistics cpuMesh,
        TerrainGpuStatistics gpuMesh)
    {
        if (Volatile.Read(ref _channel) is null)
            return;

        string row = string.Format(
            CultureInfo.InvariantCulture,
            "{0:O},{1:0.###},{2:0.###},{3:0.###},{4:0.###},{5},{6},{7},{8},{9},{10},{11},{12},{13},{14},{15},{16},{17:0.###},{18:0.###},{19},{20},{21},{22},{23},{24:0.###},{25},{26},{27},{28:0.###},{29:0.###},{30:0.###},{31:0.###},{32:0.###}",
            DateTimeOffset.UtcNow,
            _lastFrameIntervalMs,
            _lastMainUpdateMs,
            _lastSelectorMs,
            _lastUploadMs,
            lod.RootCount,
            lod.LeafCount,
            lod.Lod0,
            lod.Lod1,
            lod.Lod2,
            lod.Lod3,
            pendingCaptures,
            queuedRequests,
            inFlight,
            desiredNodes,
            workerCount,
            storage.StoredBlocks,
            storage.EditedPayloadBytes / 1048576d,
            densityCache.Bytes / 1048576d,
            densityCache.Hits,
            densityCache.Misses,
            cpuMesh.LoadedTiles,
            cpuMesh.Vertices,
            cpuMesh.Triangles,
            cpuMesh.CpuBytes / 1048576d,
            gpuMesh.ChunkCount,
            gpuMesh.Vertices,
            gpuMesh.Triangles,
            gpuMesh.VertexBytes / 1048576d,
            gpuMesh.IndexBytes / 1048576d,
            gpuMesh.CpuIndexBytes / 1048576d,
            _pendingWorkingSetBytes / 1048576d,
            _pendingManagedBytes / 1048576d);

        EnqueueSample(row);
    }

    public static void Shutdown()
    {
        Channel<Entry>? channel = Volatile.Read(ref _channel);
        if (channel is null)
            return;

        Engine("RUN_END");
        channel.Writer.TryComplete();
        _writerTask?.GetAwaiter().GetResult();
        Volatile.Write(ref _channel, null);
        _writerTask = null;

        lock (_checkpointGate)
        {
            FileStream? checkpointStream = Interlocked.Exchange(ref _checkpointStream, null);
            if (checkpointStream is not null)
            {
                try
                {
                    checkpointStream.Flush(flushToDisk: true);
                    checkpointStream.Dispose();
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine($"Diagnostic checkpoint close failed: {exception.Message}");
                }
            }
        }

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
        _frameCount = 0;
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
        double averageFrameMs = Average(_frameSum, _frameCount);
        double averageFps = averageFrameMs <= 0d ? 0d : 1000d / averageFrameMs;

        var report = new StringBuilder(2048);
        report.AppendLine("RIMCLONE ENGINE — PERFORMANCE REPORT");
        report.AppendLine($"Started UTC: {_startedUtc:O}");
        report.AppendLine($"Duration: {elapsedSeconds:0.0} s");
        report.AppendLine();
        report.AppendLine("[FRAME]");
        report.AppendLine($"Frames: {_frameCount:N0}");
        report.AppendLine($"Average FPS: {averageFps:0.0}");
        report.AppendLine($"Frame interval ms: avg={averageFrameMs:0.###}, p95<={Percentile95(_frameHistogram, _frameCount)}, max={_frameMax:0.###}");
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
        "lod_roots,lod_leaves,lod_1m,lod_2m,lod_4m,lod_8m,lod_pending_capture," +
        "lod_queue,lod_inflight,lod_desired,lod_workers,storage_blocks,storage_payload_mb," +
        "base_cache_mb,base_cache_hits,base_cache_misses,cpu_chunks,cpu_vertices,cpu_triangles," +
        "cpu_geometry_mb,gpu_chunks,gpu_vertices,gpu_triangles,gpu_vertex_mb,gpu_index_mb," +
        "gpu_wireframe_cpu_index_mb,process_working_set_mb,managed_heap_mb";
}
