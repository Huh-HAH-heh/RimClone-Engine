using System.Diagnostics;
using System.Text;

namespace RimClone.Engine.Diagnostics;

/// <summary>
/// Synchronous startup trace. Called only from the startup / main thread.
/// AutoFlush keeps the last BEGIN marker on disk if a native call terminates the process.
/// </summary>
internal static class BootTrace
{
    private static StreamWriter? _writer;
    private static int _sequence;

    public static string FilePath { get; private set; } = string.Empty;

    public static void Start()
    {
        FilePath = Path.Combine(Environment.CurrentDirectory, "boot_trace.log");
        var stream = new FileStream(
            FilePath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.ReadWrite,
            bufferSize: 4096,
            options: FileOptions.SequentialScan);

        _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true
        };

        _sequence = 0;
        Step($"TRACE_STARTED path={FilePath} autoFlush=true");
    }

    public static void Step(string message)
    {
        StreamWriter? writer = _writer;
        if (writer is null)
            return;

        int sequence = Interlocked.Increment(ref _sequence);
        writer.WriteLine(
            $"{DateTimeOffset.Now:O} +{Stopwatch.GetTimestamp()} #{sequence:D5} {message}");
    }

    public static void Stop()
    {
        Step("TRACE_STOPPED");
        StreamWriter? writer = _writer;
        _writer = null;
        writer?.Dispose();
    }
}
