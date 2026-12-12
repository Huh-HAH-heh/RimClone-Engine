using System.Diagnostics;

using Brutal;
using Brutal.Memory;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;
using RimClone.Engine.Diagnostics;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.Graphics;

internal sealed unsafe partial class VulkanTerrainRenderer
{
    public void UploadTerrainChunk(TerrainSurfacePacket packet)
    {
        ArgumentNullException.ThrowIfNull(packet);
        long started = Stopwatch.GetTimestamp();

        if (_terrainChunks.TryGetValue(packet.Chunk, out GpuChunk? previous) &&
            previous.GeometryHash == packet.GeometryHash)
        {
            TerrainDiagnostics.Gpu(
                $"UPLOAD_SKIP tile={packet.Chunk} hash={packet.GeometryHash:X16} " +
                $"triangles={packet.TriangleCount} reason=unchanged");
            return;
        }

        TerrainGpuMeshData mesh = TerrainGpuMeshAdapter.Build(packet);
        double convertMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (mesh.Vertices.Length == 0)
        {
            RemoveTerrainChunk(packet.Chunk);
            return;
        }

        ByteSize vertexSize = ByteSize.Of(mesh.Vertices);
        VkResult result = _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = vertexSize,
                Usage = VkBufferUsageFlags.VertexBufferBit
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags =
                    VmaAllocationCreateFlags.HostAccessSequentialWriteBit |
                    VmaAllocationCreateFlags.MappedBit
            },
            out VkBuffer newBuffer,
            out VmaAllocation newAllocation,
            out VmaAllocationInfo allocationInfo);

        if (result != VkResult.Success)
            throw new InvalidOperationException($"VMA terrain vertex allocation failed: {result}.");

        mesh.Vertices.AsSpan().CopyTo(
            new Span<TerrainGpuVertex>((void*)allocationInfo.PMappedData, mesh.Vertices.Length));

        _allocator.FlushAllocation(newAllocation, ByteSize.Zero, vertexSize);

        // A new buffer is not referenced by an in-flight frame. Wait only
        // when replacing a buffer that the previous frame may still use.
        double waitMs = 0d;
        if (previous is not null)
        {
            long waitStarted = Stopwatch.GetTimestamp();
            _device.WaitForFence(_frameFence, -1);
            waitMs = Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds;
            _allocator.DestroyBuffer(previous.Buffer, previous.Allocation);
            if (previous.HasWireBuffer)
            {
                _allocator.DestroyBuffer(previous.WireBuffer, previous.WireAllocation);
                _gpuVertexCount -= previous.WireVertexCount;
                _gpuVertexBytes -= previous.WireVertexBytes;
            }
            _gpuVertexCount -= previous.VertexCount;
            _gpuTriangleCount -= previous.TriangleCount;
            _gpuVertexBytes -= previous.VertexBytes;
        }

        long newVertexBytes = (long)vertexSize.Bytes;
        _terrainChunks[packet.Chunk] = new GpuChunk(
            newBuffer,
            newAllocation,
            mesh.DrawRanges,
            packet.GeometryHash,
            mesh.Vertices.Length,
            newVertexBytes,
            packet.TriangleCount,
            packet);

        _gpuVertexCount += mesh.Vertices.Length;
        _gpuTriangleCount += packet.TriangleCount;
        _gpuVertexBytes += newVertexBytes;

        TerrainDiagnostics.Gpu(
            $"UPLOAD tile={packet.Chunk} hash={packet.GeometryHash:X16} " +
            $"vertices={mesh.Vertices.Length} triangles={packet.TriangleCount} bytes={newVertexBytes} " +
            $"replaced={previous is not null} meshConversion={convertMs:0.###}ms " +
            $"fenceWait={waitMs:0.###}ms total={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}ms");
    }

    public void RemoveTerrainChunk(TerrainChunkCoord coordinate)
    {
        Span<TerrainChunkCoord> single = stackalloc TerrainChunkCoord[1];
        single[0] = coordinate;
        RemoveTerrainChunks(single);
    }

    public void RemoveTerrainChunks(ReadOnlySpan<TerrainChunkCoord> coordinates)
    {
        bool hasBuffers = false;
        foreach (TerrainChunkCoord coordinate in coordinates)
        {
            if (_terrainChunks.ContainsKey(coordinate))
            {
                hasBuffers = true;
                break;
            }
        }

        if (!hasBuffers)
            return;

        long waitStarted = Stopwatch.GetTimestamp();
        _device.WaitForFence(_frameFence, -1);
        double waitMs = Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds;
        if (waitMs >= 1d)
            TerrainDiagnostics.Gpu($"REMOVE_FENCE_WAIT tiles={coordinates.Length} elapsed={waitMs:0.###}ms");

        foreach (TerrainChunkCoord coordinate in coordinates)
        {
            if (!_terrainChunks.Remove(coordinate, out GpuChunk? chunk))
                continue;

            _allocator.DestroyBuffer(chunk.Buffer, chunk.Allocation);
            if (chunk.HasWireBuffer)
            {
                _allocator.DestroyBuffer(chunk.WireBuffer, chunk.WireAllocation);
                _gpuVertexCount -= chunk.WireVertexCount;
                _gpuVertexBytes -= chunk.WireVertexBytes;
            }
            _gpuVertexCount -= chunk.VertexCount;
            _gpuTriangleCount -= chunk.TriangleCount;
            _gpuVertexBytes -= chunk.VertexBytes;
            TerrainDiagnostics.Gpu(
                $"REMOVE tile={coordinate} vertices={chunk.VertexCount} triangles={chunk.TriangleCount}");
        }
    }
    

    private void EnsureTerrainWireBuffers(bool useDetailedSurface)
    {
        if (_terrainChunks.TryGetValue(new TerrainChunkCoord(-1, -1, -1), out GpuChunk? overview))
            EnsureWireBuffer(overview);

        if (!useDetailedSurface)
            return;

        foreach (TerrainChunkCoord coordinate in _terrainChunks.Keys)
        {
            if (coordinate.X < 0 || coordinate.Y < 0 || coordinate.Z < 0)
                continue;

            EnsureWireBuffer(_terrainChunks[coordinate]);
        }
    }

    private void EnsureWireBuffer(GpuChunk chunk)
    {
        if (chunk.HasWireBuffer)
            return;

        TerrainGpuVertex[] vertices = TerrainGpuMeshAdapter.BuildWireVertices(chunk.Packet);
        chunk.HasWireBuffer = true;
        chunk.WireVertexCount = vertices.Length;
        if (vertices.Length == 0)
            return;

        ByteSize vertexSize = ByteSize.Of(vertices);
        VkResult result = _allocator.CreateBuffer(
            new VkBufferCreateInfo
            {
                Size = vertexSize,
                Usage = VkBufferUsageFlags.VertexBufferBit
            },
            new VmaAllocationCreateInfo
            {
                Usage = VmaMemoryUsage.Auto,
                Flags =
                    VmaAllocationCreateFlags.HostAccessSequentialWriteBit |
                    VmaAllocationCreateFlags.MappedBit
            },
            out VkBuffer buffer,
            out VmaAllocation allocation,
            out VmaAllocationInfo allocationInfo);

        if (result != VkResult.Success)
        {
            chunk.HasWireBuffer = false;
            chunk.WireVertexCount = 0;
            throw new InvalidOperationException($"VMA terrain wire allocation failed: {result}.");
        }

        vertices.AsSpan().CopyTo(
            new Span<TerrainGpuVertex>((void*)allocationInfo.PMappedData, vertices.Length));
        _allocator.FlushAllocation(allocation, ByteSize.Zero, vertexSize);

        chunk.WireBuffer = buffer;
        chunk.WireAllocation = allocation;
        chunk.WireVertexBytes = (long)vertexSize.Bytes;
        _gpuVertexCount += chunk.WireVertexCount;
        _gpuVertexBytes += chunk.WireVertexBytes;
    }

    private void DrawTerrainWireframeOverview(VkPipeline pipeline)
    {
        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, pipeline);
        DrawWireChunk(new TerrainChunkCoord(-1, -1, -1));
    }

    private void DrawTerrainWireframeDetails(VkPipeline pipeline, bool useDetailedSurface)
    {
        if (!useDetailedSurface)
            return;

        _commandBuffer.BindPipeline(VkPipelineBindPoint.Graphics, pipeline);
        foreach (TerrainChunkCoord coordinate in _terrainChunks.Keys)
        {
            if (coordinate.X >= 0 && coordinate.Y >= 0 && coordinate.Z >= 0)
                DrawWireChunk(coordinate);
        }
    }

    private void DrawWireChunk(TerrainChunkCoord coordinate)
    {
        if (!_terrainChunks.TryGetValue(coordinate, out GpuChunk? chunk) ||
            !chunk.HasWireBuffer ||
            chunk.WireVertexCount == 0)
            return;

        _commandBuffer.BindVertexBuffers(
            0,
            [chunk.WireBuffer],
            [new ByteSize64(0)]);
        _commandBuffer.Draw(chunk.WireVertexCount, 1, 0, 0);
    }

    private void DrawTerrainChunk(TerrainChunkCoord coordinate)
    {
        if (!_terrainChunks.TryGetValue(coordinate, out GpuChunk? chunk))
            return;

        _commandBuffer.BindPipeline(
            VkPipelineBindPoint.Graphics,
            _terrainPipeline);
        _commandBuffer.BindVertexBuffers(
            0,
            [chunk.Buffer],
            [new ByteSize64(0)]);

        foreach (TerrainDrawRange range in chunk.DrawRanges)
            _commandBuffer.Draw(range.VertexCount, 1, range.FirstVertex, 0);
    }


    private sealed class GpuChunk
    {
        public VkBuffer Buffer { get; }
        public VmaAllocation Allocation { get; }
        public TerrainDrawRange[] DrawRanges { get; }
        public ulong GeometryHash { get; }
        public int VertexCount { get; }
        public long VertexBytes { get; }
        public int TriangleCount { get; }
        public TerrainSurfacePacket Packet { get; }

        public VkBuffer WireBuffer { get; set; }
        public VmaAllocation WireAllocation { get; set; }
        public bool HasWireBuffer { get; set; }
        public int WireVertexCount { get; set; }
        public long WireVertexBytes { get; set; }

        public GpuChunk(
            VkBuffer buffer,
            VmaAllocation allocation,
            TerrainDrawRange[] drawRanges,
            ulong geometryHash,
            int vertexCount,
            long vertexBytes,
            int triangleCount,
            TerrainSurfacePacket packet)
        {
            Buffer = buffer;
            Allocation = allocation;
            DrawRanges = drawRanges;
            GeometryHash = geometryHash;
            VertexCount = vertexCount;
            VertexBytes = vertexBytes;
            TriangleCount = triangleCount;
            Packet = packet;
        }
    }
}
