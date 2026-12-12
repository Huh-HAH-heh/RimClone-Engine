using Brutal;
using Brutal.Memory;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Brutal.VulkanApi.Vma;
using RimClone.Engine.Terrain;

namespace RimClone.Engine.Graphics;

internal sealed unsafe partial class VulkanTerrainRenderer
{
    public void UploadTerrainChunk(TerrainSurfacePacket packet)
    {
        ArgumentNullException.ThrowIfNull(packet);

        if (_terrainChunks.TryGetValue(packet.Chunk, out GpuChunk? previous) &&
            previous.GeometryHash == packet.GeometryHash)
            return;

        TerrainGpuMeshData mesh = TerrainGpuMeshAdapter.Build(packet);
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

        // Build and upload the replacement first. Wait only for the previous
        // submitted frame before releasing the buffer it may still reference.
        _device.WaitForFence(_frameFence, -1);

        if (previous is not null)
        {
            _allocator.DestroyBuffer(previous.Buffer, previous.Allocation);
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
            packet.TriangleCount);

        _gpuVertexCount += mesh.Vertices.Length;
        _gpuTriangleCount += packet.TriangleCount;
        _gpuVertexBytes += newVertexBytes;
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

        _device.WaitForFence(_frameFence, -1);

        foreach (TerrainChunkCoord coordinate in coordinates)
        {
            if (!_terrainChunks.Remove(coordinate, out GpuChunk? chunk))
                continue;

            _allocator.DestroyBuffer(chunk.Buffer, chunk.Allocation);
            _gpuVertexCount -= chunk.VertexCount;
            _gpuTriangleCount -= chunk.TriangleCount;
            _gpuVertexBytes -= chunk.VertexBytes;
        }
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

        public GpuChunk(
            VkBuffer buffer,
            VmaAllocation allocation,
            TerrainDrawRange[] drawRanges,
            ulong geometryHash,
            int vertexCount,
            long vertexBytes,
            int triangleCount)
        {
            Buffer = buffer;
            Allocation = allocation;
            DrawRanges = drawRanges;
            GeometryHash = geometryHash;
            VertexCount = vertexCount;
            VertexBytes = vertexBytes;
            TriangleCount = triangleCount;
        }
    }
}
