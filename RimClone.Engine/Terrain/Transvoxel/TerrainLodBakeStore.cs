using System.Numerics;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using RimClone.Engine.Diagnostics;
using RimClone.Engine.Graphics;

namespace RimClone.Engine.Terrain;

/// <summary>
/// Persistent, source-versioned cache of completed Transvoxel node meshes.
/// Cache writes are bounded and drained by a dedicated background writer.
/// </summary>
internal sealed class TerrainLodBakeStore : IAsyncDisposable
{
    private const uint Magic = 0x444F4C52; // RLOD
    private const int FormatVersion = 2;
    private const long MaxQueuedBytes = 128L * 1024 * 1024;
    private const long MaxCacheBytes = 4L * 1024 * 1024 * 1024;
    private const long PruneTargetBytes = 3L * 1024 * 1024 * 1024;
    private const long MaxFileBytes = 512L * 1024 * 1024;
    private const int MaxVertices = 16_000_000;
    private const int MaxIndices = 96_000_000;

    private readonly string _cacheRoot;
    private readonly string _cacheDirectory;
    private readonly bool _enabled;
    private readonly Channel<WriteRequest> _writes;
    private readonly ConcurrentDictionary<string, byte> _unusableEntries = new(StringComparer.Ordinal);
    private readonly Task _writerTask;
    private long _pendingBytes;
    private int _cacheHits;
    private int _cacheWrites;
    private int _writeErrors;
    private int _writesSincePrune;
    private int _missingAfterProbe;

    private readonly record struct WriteRequest(
        TerrainLodDrawCommand Command,
        ulong SourceFingerprint,
        TerrainLodMeshPacket? Packet,
        long EstimatedBytes);

    public TerrainLodBakeStore(ulong worldFingerprint, int chunkCells)
    {
        string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localData))
            localData = AppContext.BaseDirectory;

        _cacheRoot = Path.Combine(localData, "RimClone", "Cache", "TerrainLod");
        _cacheDirectory = Path.Combine(
            _cacheRoot,
            $"{worldFingerprint:X16}_c{chunkCells}_v{FormatVersion}");

        bool enabled;
        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            enabled = true;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            enabled = false;
            TerrainDiagnostics.Meshing(
                $"LOD_BAKE_DISABLED type={exception.GetType().Name} message={exception.Message}");
        }

        _enabled = enabled;
        _writes = Channel.CreateBounded<WriteRequest>(
            new BoundedChannelOptions(32)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleWriter = false,
                SingleReader = true,
                AllowSynchronousContinuations = false
            });
        _writerTask = Task.Run(WriteLoopAsync);
    }

    public bool Contains(in TerrainLodDrawCommand command, ulong sourceFingerprint)
    {
        if (!_enabled)
            return false;

        string path = GetPath(command, sourceFingerprint);
        return !_unusableEntries.ContainsKey(path) && File.Exists(path);
    }

    /// <summary>
    /// A successful read can return a null packet: that is a persisted
    /// surface-free classification, not a cache miss.
    /// </summary>
    public bool TryLoad(
        in TerrainLodDrawCommand command,
        ulong sourceFingerprint,
        long sourceVersion,
        out TerrainLodMeshPacket? packet)
    {
        packet = null;
        if (!_enabled)
            return false;

        string path = GetPath(command, sourceFingerprint);
        if (!File.Exists(path))
        {
            // Contains() can observe a bake immediately before another process
            // prunes it. Remember the miss so the coordinator captures a fresh
            // snapshot on its retry instead of probing the same dead path forever.
            _unusableEntries.TryAdd(path, 0);
            int misses = Interlocked.Increment(ref _missingAfterProbe);
            if (misses <= 4 || (misses & 255) == 0)
            {
                TerrainDiagnostics.Meshing(
                    $"LOD_BAKE_PROBE_MISS count={misses} node={command.Node.Lod}:" +
                    $"{command.Node.X},{command.Node.Y},{command.Node.Z} " +
                    $"source={sourceFingerprint:X16} action=recapture");
            }
            return false;
        }

        try
        {
            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                64 * 1024, FileOptions.SequentialScan);
            if (stream.Length < 76 || stream.Length > MaxFileBytes)
                throw new InvalidDataException("Invalid LOD bake file size.");

            using var reader = new BinaryReader(stream);
            if (reader.ReadUInt32() != Magic ||
                reader.ReadInt32() != FormatVersion)
                throw new InvalidDataException("Unsupported LOD bake header.");

            ulong storedFingerprint = reader.ReadUInt64();
            var storedNode = new TerrainLodNodeKey(
                reader.ReadInt32(), reader.ReadInt32(),
                reader.ReadInt32(), reader.ReadInt32());
            byte storedMask = reader.ReadByte();
            bool hasSurface = reader.ReadByte() != 0;
            _ = reader.ReadUInt16();
            ulong geometryHash = reader.ReadUInt64();

            int cpuVertexCount = reader.ReadInt32();
            int cpuIndexCount = reader.ReadInt32();
            int triangleCount = reader.ReadInt32();
            int gpuVertexCount = reader.ReadInt32();
            int gpuIndexCount = reader.ReadInt32();
            int gpuIndexFormat = reader.ReadInt32();
            int drawRangeCount = reader.ReadInt32();
            int meshletCount = reader.ReadInt32();

            if (storedFingerprint != sourceFingerprint ||
                storedNode != command.Node ||
                storedMask != command.TransitionMask)
                throw new InvalidDataException("LOD bake source or node identity mismatch.");

            if (!hasSurface)
            {
                if (geometryHash != 0 ||
                    cpuVertexCount != 0 || cpuIndexCount != 0 || triangleCount != 0 ||
                    gpuVertexCount != 0 || gpuIndexCount != 0 || drawRangeCount != 0 ||
                    meshletCount != 0 || stream.Position != stream.Length)
                    throw new InvalidDataException("Invalid empty-node LOD bake.");

                RecordCacheHit(path, command, sourceFingerprint, empty: true);
                return true;
            }

            if (cpuVertexCount is <= 0 or > MaxVertices ||
                cpuIndexCount is <= 0 or > MaxIndices ||
                cpuIndexCount % 3 != 0 ||
                triangleCount != cpuIndexCount / 3 ||
                gpuVertexCount is <= 0 or > MaxVertices ||
                gpuIndexCount is <= 0 or > MaxIndices ||
                gpuIndexCount % 3 != 0 ||
                gpuIndexCount != cpuIndexCount ||
                gpuIndexFormat is < 0 or > 1 ||
                drawRangeCount is <= 0 or > 65_536 ||
                meshletCount is < 0 or > 8_000_000)
                throw new InvalidDataException("Invalid LOD bake array dimensions.");

            long expectedLength = 76L +
                (long)cpuVertexCount * Unsafe.SizeOf<Vector3>() * 2L +
                (long)cpuIndexCount * sizeof(uint) +
                (long)triangleCount * sizeof(ushort) * 2 +
                (long)gpuVertexCount * Unsafe.SizeOf<TerrainGpuVertex>() +
                (long)gpuIndexCount * (gpuIndexFormat == 0 ? sizeof(ushort) : sizeof(uint)) +
                (long)drawRangeCount * Unsafe.SizeOf<TerrainDrawRange>() +
                (long)meshletCount * Unsafe.SizeOf<TerrainMeshletBounds>();
            if (expectedLength != stream.Length)
                throw new InvalidDataException(
                    $"LOD bake payload length mismatch: file={stream.Length}, expected={expectedLength}, " +
                    $"gpuVertexStride={Unsafe.SizeOf<TerrainGpuVertex>()}, " +
                    $"drawRangeStride={Unsafe.SizeOf<TerrainDrawRange>()}, " +
                    $"meshletStride={Unsafe.SizeOf<TerrainMeshletBounds>()}.");

            var positions = new Vector3[cpuVertexCount];
            var normals = new Vector3[cpuVertexCount];
            var indices = new uint[cpuIndexCount];
            var materials = new ushort[triangleCount];
            var flags = new ushort[triangleCount];
            var gpuVertices = new TerrainGpuVertex[gpuVertexCount];
            ushort[]? indices16 = gpuIndexFormat == 0
                ? new ushort[gpuIndexCount]
                : null;
            uint[]? indices32 = gpuIndexFormat == 1
                ? new uint[gpuIndexCount]
                : null;
            var drawRanges = new TerrainDrawRange[drawRangeCount];
            var meshlets = new TerrainMeshletBounds[meshletCount];

            ReadArray(reader, positions);
            ReadArray(reader, normals);
            ReadArray(reader, indices);
            ReadArray(reader, materials);
            ReadArray(reader, flags);
            ReadArray(reader, gpuVertices);
            if (indices16 is not null)
                ReadArray(reader, indices16);
            else
                ReadArray(reader, indices32!);
            ReadArray(reader, drawRanges);
            ReadArray(reader, meshlets);

            if (stream.Position != stream.Length)
                throw new InvalidDataException("Unexpected trailing LOD bake data.");

            foreach (uint index in indices)
                if (index >= (uint)cpuVertexCount)
                    throw new InvalidDataException("CPU LOD index is outside the vertex array.");

            if (indices16 is not null)
            {
                foreach (ushort index in indices16)
                    if (index >= gpuVertexCount)
                        throw new InvalidDataException("GPU LOD index is outside the vertex array.");
            }
            else
            {
                foreach (uint index in indices32!)
                    if (index >= (uint)gpuVertexCount)
                        throw new InvalidDataException("GPU LOD index is outside the vertex array.");
            }

            int expectedRangeStart = 0;
            foreach (TerrainDrawRange range in drawRanges)
            {
                if (range.FirstIndex != expectedRangeStart ||
                    range.IndexCount <= 0 ||
                    range.IndexCount % 3 != 0 ||
                    range.IndexCount > gpuIndexCount - expectedRangeStart)
                    throw new InvalidDataException("Invalid GPU LOD material range.");
                expectedRangeStart += range.IndexCount;
            }

            if (expectedRangeStart != gpuIndexCount)
                throw new InvalidDataException("GPU LOD material ranges do not cover all indices.");

            var gpuMesh = new TerrainGpuMeshData(
                gpuVertices, indices16, indices32, drawRanges, meshlets, geometryHash);
            packet = new TerrainLodMeshPacket(
                command.Node,
                command.TransitionMask,
                positions,
                normals,
                indices,
                materials,
                flags,
                sourceVersion,
                geometryHash)
            {
                PreparedGpuMesh = gpuMesh
            };

            RecordCacheHit(path, command, sourceFingerprint, empty: false);
            return true;
        }
        catch (Exception exception) when (
            exception is not OutOfMemoryException &&
            exception is not StackOverflowException &&
            exception is not OperationCanceledException)
        {
            _unusableEntries.TryAdd(path, 0);
            TryDelete(path);
            TerrainDiagnostics.Meshing(
                $"LOD_BAKE_INVALID node={command.Node.Lod}:{command.Node.X},{command.Node.Y},{command.Node.Z} " +
                $"type={exception.GetType().Name} message={exception.Message}");
            return false;
        }
    }

    public bool QueueSave(
        in TerrainLodDrawCommand command,
        ulong sourceFingerprint,
        TerrainLodMeshPacket? packet)
    {
        if (!_enabled)
            return false;

        long estimatedBytes = EstimateBytes(packet);
        if (estimatedBytes > MaxQueuedBytes)
            return false;

        long pending = Interlocked.Add(ref _pendingBytes, estimatedBytes);
        if (pending > MaxQueuedBytes)
        {
            Interlocked.Add(ref _pendingBytes, -estimatedBytes);
            return false;
        }

        // The sample block is transient diagnostic input; only immutable geometry
        // and its already optimized GPU representation belong in the disk cache.
        TerrainLodMeshPacket? savedPacket = packet is TerrainLodMeshPacket value
            ? value with { GpuSourceSamples = null }
            : null;

        if (_writes.Writer.TryWrite(new WriteRequest(
                command, sourceFingerprint, savedPacket, estimatedBytes)))
            return true;

        Interlocked.Add(ref _pendingBytes, -estimatedBytes);
        return false;
    }

    private string GetPath(
        in TerrainLodDrawCommand command,
        ulong sourceFingerprint) =>
        Path.Combine(
            _cacheDirectory,
            $"L{command.Node.Lod}_{command.Node.X}_{command.Node.Y}_{command.Node.Z}_" +
            $"T{command.TransitionMask:X2}_{sourceFingerprint:X16}.rlod");

    private static long EstimateBytes(TerrainLodMeshPacket? packet)
    {
        if (packet is not TerrainLodMeshPacket value)
            return 76;

        TerrainGpuMeshData? gpu = value.PreparedGpuMesh;
        if (gpu is null)
            return long.MaxValue;

        return 76L +
            (long)value.Positions.Length * Unsafe.SizeOf<Vector3>() +
            (long)value.Normals.Length * Unsafe.SizeOf<Vector3>() +
            (long)value.Indices.Length * sizeof(uint) +
            (long)value.MaterialIds.Length * sizeof(ushort) +
            (long)value.Flags.Length * sizeof(ushort) +
            (long)gpu.Vertices.Length * Unsafe.SizeOf<TerrainGpuVertex>() +
            (long)gpu.IndexCount * (gpu.Uses16BitIndices ? sizeof(ushort) : sizeof(uint)) +
            (long)gpu.DrawRanges.Length * Unsafe.SizeOf<TerrainDrawRange>() +
            (long)gpu.Meshlets.Length * Unsafe.SizeOf<TerrainMeshletBounds>();
    }

    private async Task WriteLoopAsync()
    {
        await foreach (WriteRequest request in _writes.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                Write(request);
                int writes = Interlocked.Increment(ref _cacheWrites);
                if (writes <= 4 || (writes & 255) == 0)
                    TerrainDiagnostics.Meshing(
                        $"LOD_BAKE_WRITE count={writes} pendingBytes={Volatile.Read(ref _pendingBytes)}");
                if (++_writesSincePrune >= 128)
                {
                    _writesSincePrune = 0;
                    PruneCache();
                }
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or
                ArgumentException or InvalidOperationException)
            {
                int errors = Interlocked.Increment(ref _writeErrors);
                if (errors <= 4 || (errors & 63) == 0)
                {
                    TerrainDiagnostics.Meshing(
                        $"LOD_BAKE_WRITE_ERROR count={errors} type={exception.GetType().Name} message={exception.Message}");
                }
            }
            finally
            {
                Interlocked.Add(ref _pendingBytes, -request.EstimatedBytes);
            }
        }
    }

    private void Write(in WriteRequest request)
    {
        string path = GetPath(request.Command, request.SourceFingerprint);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";

        string stage = "create-temp";
        try
        {
            // Close the temp file before renaming it. On Windows the previous
            // using-var lifetime kept FileShare.None open through File.Move,
            // causing ERROR_SHARING_VIOLATION for every successful bake write.
            using (var stream = new FileStream(
                       temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       64 * 1024, FileOptions.SequentialScan))
            using (var writer = new BinaryWriter(stream))
            {
                stage = "serialize";
                TerrainLodMeshPacket? packet = request.Packet;
                bool hasSurface = packet is TerrainLodMeshPacket value && value.TriangleCount > 0;
                TerrainGpuMeshData? gpu = hasSurface ? packet!.Value.PreparedGpuMesh : null;
                if (hasSurface && gpu is null)
                    throw new InvalidOperationException("A baked surface packet must include prepared GPU data.");

                writer.Write(Magic);
                writer.Write(FormatVersion);
                writer.Write(request.SourceFingerprint);
                writer.Write(request.Command.Node.Lod);
                writer.Write(request.Command.Node.X);
                writer.Write(request.Command.Node.Y);
                writer.Write(request.Command.Node.Z);
                writer.Write(request.Command.TransitionMask);
                writer.Write((byte)(hasSurface ? 1 : 0));
                writer.Write((ushort)0);
                writer.Write(hasSurface ? packet!.Value.GeometryHash : 0UL);

                writer.Write(hasSurface ? packet!.Value.Positions.Length : 0);
                writer.Write(hasSurface ? packet!.Value.Indices.Length : 0);
                writer.Write(hasSurface ? packet!.Value.TriangleCount : 0);
                writer.Write(hasSurface ? gpu!.Vertices.Length : 0);
                writer.Write(hasSurface ? gpu!.IndexCount : 0);
                writer.Write(hasSurface && !gpu!.Uses16BitIndices ? 1 : 0);
                writer.Write(hasSurface ? gpu!.DrawRanges.Length : 0);
                writer.Write(hasSurface ? gpu!.Meshlets.Length : 0);

                if (hasSurface)
                {
                    TerrainLodMeshPacket surface = packet!.Value;
                    WriteArray(writer, surface.Positions);
                    WriteArray(writer, surface.Normals);
                    WriteArray(writer, surface.Indices);
                    WriteArray(writer, surface.MaterialIds);
                    WriteArray(writer, surface.Flags);
                    WriteArray(writer, gpu!.Vertices);
                    if (gpu.Indices16 is not null)
                        WriteArray(writer, gpu.Indices16);
                    else
                        WriteArray(writer, gpu.Indices32!);
                    WriteArray(writer, gpu.DrawRanges);
                    WriteArray(writer, gpu.Meshlets);
                }

                stage = "flush";
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            stage = "rename";
            File.Move(temporary, path, overwrite: true);
            _unusableEntries.TryRemove(path, out _);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            throw new IOException(
                $"stage={stage} file={Path.GetFileName(path)}: {exception.Message}",
                exception);
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    private void PruneCache()
    {
        if (!Directory.Exists(_cacheRoot))
            return;

        var files = new List<FileInfo>();
        long totalBytes = 0;
        foreach (string path in Directory.EnumerateFiles(
                     _cacheRoot, "*.rlod", SearchOption.AllDirectories))
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                    continue;
                files.Add(info);
                totalBytes += info.Length;
            }
            catch (IOException)
            {
            }
        }

        if (totalBytes <= MaxCacheBytes)
            return;

        files.Sort(static (left, right) =>
            left.LastWriteTimeUtc.CompareTo(right.LastWriteTimeUtc));

        int removed = 0;
        foreach (FileInfo file in files)
        {
            try
            {
                long length = file.Length;
                file.Delete();
                totalBytes -= length;
                removed++;
                if (totalBytes <= PruneTargetBytes)
                    break;
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        if (removed > 0)
            TerrainDiagnostics.Meshing(
                $"LOD_BAKE_PRUNE deleted={removed} remainingBytes={totalBytes}");
    }

    private void RecordCacheHit(
        string path,
        in TerrainLodDrawCommand command,
        ulong sourceFingerprint,
        bool empty)
    {
        int hits = Interlocked.Increment(ref _cacheHits);
        if (hits <= 4 || (hits & 255) == 0)
            TerrainDiagnostics.Meshing(
                $"LOD_BAKE_HIT count={hits} node={command.Node.Lod}:{command.Node.X},{command.Node.Y},{command.Node.Z} " +
                $"empty={empty} source={sourceFingerprint:X16}");

        if ((hits & 31) == 0)
        {
            try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void WriteArray<T>(BinaryWriter writer, T[] values)
        where T : unmanaged =>
        writer.Write(MemoryMarshal.AsBytes(values.AsSpan()));

    private static void ReadArray<T>(BinaryReader reader, T[] values)
        where T : unmanaged
    {
        Span<byte> bytes = MemoryMarshal.AsBytes(values.AsSpan());
        int offset = 0;
        while (offset < bytes.Length)
        {
            int read = reader.Read(bytes[offset..]);
            if (read == 0)
                throw new EndOfStreamException();
            offset += read;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        _writes.Writer.TryComplete();
        await _writerTask.ConfigureAwait(false);
    }
}
