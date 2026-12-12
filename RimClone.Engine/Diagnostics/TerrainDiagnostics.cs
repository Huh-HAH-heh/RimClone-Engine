using System.Threading.Channels;

namespace RimClone.Engine.Diagnostics;

/// <summary>
/// Per-run asynchronous diagnostics. Subsystems write to separate files;
/// one background consumer owns all file handles.
/// </summary>
internal static class TerrainDiagnostics
{
    private readonly record struct Entry(
        DateTimeOffset Timestamp,
        long Sequence,
        string Stream,
        string Message);

    private static Channel<Entry>? _channel;
    private static Task? _writerTask;
    private static string? _directory;
    private static long _sequence;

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

        _channel = Channel.CreateUnbounded<Entry>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });

        _writerTask = Task.Run(() => WriteLoopAsync(_channel.Reader));
        Engine($"Diagnostics started. Directory={_directory}");
        return _directory;
    }

    public static void Engine(string message) => Write("engine", message);
    public static void Editor(string message) => Write("terrain-editor", message);
    public static void Raycast(string message) => Write("terrain-raycast", message);
    public static void World(string message) => Write("terrain-world", message);
    public static void Meshing(string message) => Write("terrain-meshing", message);
    public static void Gpu(string message) => Write("terrain-gpu", message);
    public static void Camera(string message) => Write("camera-input", message);

    public static void Shutdown()
    {
        Channel<Entry>? channel = _channel;
        if (channel is null)
            return;

        Engine("Diagnostics stopping.");
        channel.Writer.TryComplete();
        _writerTask?.GetAwaiter().GetResult();
        _channel = null;
        _writerTask = null;
    }

    private static void Write(string stream, string message)
    {
        Channel<Entry>? channel = Volatile.Read(ref _channel);
        if (channel is null)
            return;

        channel.Writer.TryWrite(new Entry(
            DateTimeOffset.UtcNow,
            Interlocked.Increment(ref _sequence),
            stream,
            message));
    }

    private static async Task WriteLoopAsync(ChannelReader<Entry> reader)
    {
        var writers = new Dictionary<string, StreamWriter>(StringComparer.Ordinal);
        int pendingFlushes = 0;

        try
        {
            await foreach (Entry entry in reader.ReadAllAsync())
            {
                if (!writers.TryGetValue(entry.Stream, out StreamWriter? writer))
                {
                    string path = Path.Combine(_directory!, entry.Stream + ".log");
                    writer = new StreamWriter(new FileStream(
                        path,
                        FileMode.Append,
                        FileAccess.Write,
                        FileShare.Read,
                        16 * 1024,
                        FileOptions.Asynchronous | FileOptions.SequentialScan));
                    writers.Add(entry.Stream, writer);
                }

                await writer.WriteLineAsync(
                    $"{entry.Timestamp:O} [{entry.Sequence:D8}] {entry.Message}");

                if (++pendingFlushes < 32)
                    continue;

                foreach (StreamWriter openWriter in writers.Values)
                    await openWriter.FlushAsync();

                pendingFlushes = 0;
            }
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Diagnostics writer failed: {exception}");
        }
        finally
        {
            foreach (StreamWriter writer in writers.Values)
            {
                try
                {
                    await writer.FlushAsync();
                    await writer.DisposeAsync();
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine($"Diagnostics flush failed: {exception.Message}");
                }
            }
        }
    }
}
